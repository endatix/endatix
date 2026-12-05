using System.Diagnostics;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Features;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Modules.Jobs.Tests.Features;

/// <summary>
/// Enqueue behaviour against a real (in-memory) context, so the committed row shape is exercised
/// rather than asserted against a mock's recorded calls.
/// </summary>
public class BackgroundJobQueueTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 8, 14, 12, 0, 0, DateTimeKind.Utc);

    private readonly TestJobsDbContext _dbContext;
    private readonly BackgroundJobQueue _queue;
    private readonly IJobWakeup _wakeup = Substitute.For<IJobWakeup>();

    public BackgroundJobQueueTests()
    {
        _dbContext = new TestJobsDbContext(TestJobsDbContext.InMemoryOptions(), new FixedTenantContext(0));

        var clock = Substitute.For<IDateTimeProvider>();
        clock.UtcNow.Returns(new DateTimeOffset(Now));
        clock.Now.Returns(new DateTimeOffset(Now));

        _queue = new BackgroundJobQueue(_dbContext, clock, _wakeup);
    }

    public void Dispose() => _dbContext.Dispose();

    private static BackgroundJobRequest Request(string jobType = "SubmissionExport", long tenantId = 7) =>
        new(jobType, """{"formId":"1"}""", tenantId);

    private BackgroundJobQueue QueueWith(IJobsDbContext dbContext, IJobMetrics? metrics = null)
    {
        var clock = Substitute.For<IDateTimeProvider>();
        clock.UtcNow.Returns(new DateTimeOffset(Now));

        return new BackgroundJobQueue(dbContext, clock, _wakeup, metrics);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(-24, false)]
    public async Task EnqueueAsync_RunAt_PersistsTheJobDueThenOrNowWhenPastAndWakesItSo(int hoursFromNow, bool later)
    {
        // Arrange — "now" is the scheduler's own clock, so a wake-up due now names no time.
        var runAt = new DateTimeOffset(Now).AddHours(hoursFromNow);
        IReadOnlyList<JobWakeup>? wakeups = null;
        await _wakeup.ScheduleAndCommitAsync(
            Arg.Any<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction>(),
            Arg.Do<IReadOnlyList<JobWakeup>>(scheduled => wakeups = scheduled),
            Arg.Any<CancellationToken>());

        // Act
        await _queue.EnqueueAsync(Request() with { RunAt = runAt }, TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.NextAttemptAt.Should().Be(later ? runAt.UtcDateTime : Now);
        wakeups.Should().ContainSingle().Which.At.Should().Be(later ? runAt : null);
    }

    [Fact]
    public async Task EnqueueAsync_ValidRequest_PersistsAnImmediatelyEligibleJob()
    {
        // Arrange
        var request = Request();

        // Act
        var jobId = await _queue.EnqueueAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.Id.Should().Be(jobId).And.NotBe(0);
        job.Status.Should().Be(JobStatus.Pending);
        job.JobType.Should().Be("SubmissionExport");
        job.TenantId.Should().Be(7);
        job.PayloadJson.Should().Be("""{"formId":"1"}""");
        job.AttemptCount.Should().Be(0);
        // Eligible now: backoff only ever moves this forward, after a failed attempt.
        job.NextAttemptAt.Should().Be(Now);
    }

    [Fact]
    public async Task EnqueueAsync_SystemEnqueuedJob_HasNoCreatingUser()
    {
        // Arrange — webhook fan-out has no requesting user.
        var request = Request("WebHookDelivery");

        // Act
        await _queue.EnqueueAsync(request, TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.CreatedByUserId.Should().BeNull();
    }

    [Fact]
    public async Task EnqueueAsync_WithinAnActivity_CapturesTheTraceId()
    {
        // Arrange — the trace has to be captured at enqueue; by execution time the request is gone.
        // A plain Activity is started directly rather than through an ActivitySource, because the
        // code under test reads Activity.Current and this needs no listener to be sampling.
        using var activity = new Activity("enqueue").Start();
        activity.Id.Should().NotBeNullOrEmpty();

        // Act
        await _queue.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.TraceId.Should().Be(activity.Id);
    }

    [Fact]
    public async Task EnqueueAsync_NoAmbientActivity_LeavesTraceIdNull()
    {
        // Arrange
        Activity.Current.Should().BeNull();

        // Act
        await _queue.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.TraceId.Should().BeNull();
    }

    [Fact]
    public async Task EnqueueManyAsync_FanOut_PersistsEveryJobAndReturnsIdsInOrder()
    {
        // Arrange — one job per webhook endpoint.
        var requests = new[]
        {
            new BackgroundJobRequest("WebHookDelivery", """{"endpoint":"a"}""", 7),
            new BackgroundJobRequest("WebHookDelivery", """{"endpoint":"b"}""", 7),
            new BackgroundJobRequest("WebHookDelivery", """{"endpoint":"c"}""", 7),
        };

        // Act
        var jobIds = await _queue.EnqueueManyAsync(requests, TestContext.Current.CancellationToken);

        // Assert
        jobIds.Should().HaveCount(3).And.OnlyHaveUniqueItems();
        var jobs = await _dbContext.BackgroundJobs.OrderBy(job => job.Id).ToListAsync(TestContext.Current.CancellationToken);
        jobs.Select(job => job.Id).Should().BeEquivalentTo(jobIds, options => options.WithStrictOrdering());
        jobs.Select(job => job.PayloadJson)
            .Should().BeEquivalentTo(requests.Select(request => request.PayloadJson));
    }

    [Fact]
    public async Task EnqueueManyAsync_SingleSaveChanges_CommitsTheBatchAtomically()
    {
        // Arrange
        var requests = Enumerable.Range(0, 5)
            .Select(index => new BackgroundJobRequest("WebHookDelivery", $$"""{"endpoint":"{{index}}"}""", 7))
            .ToArray();

        // Act
        await _queue.EnqueueManyAsync(requests, TestContext.Current.CancellationToken);

        // Assert — a fan-out that partially committed would deliver to some endpoints and silently
        // drop the rest, so the batch must be one round trip.
        _dbContext.SaveChangesCallCount.Should().Be(1);
        (await _dbContext.BackgroundJobs.CountAsync(TestContext.Current.CancellationToken)).Should().Be(5);
    }

    [Fact]
    public async Task EnqueueManyAsync_EmptyBatch_WritesNothing()
    {
        // Arrange
        // Act
        var jobIds = await _queue.EnqueueManyAsync([], TestContext.Current.CancellationToken);

        // Assert — an event with no configured endpoints must not cost a round trip.
        jobIds.Should().BeEmpty();
        _dbContext.SaveChangesCallCount.Should().Be(0);
    }

    [Fact]
    public async Task EnqueueAsync_NullRequest_Throws()
    {
        // Arrange
        // Act
        var act = async () => await _queue.EnqueueAsync(null!);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task EnqueueManyAsync_Requests_SchedulesEveryInsertedRowInItsTransaction()
    {
        // Arrange
        IReadOnlyList<long>? scheduledIds = null;
        await _wakeup.ScheduleAndCommitAsync(
            Arg.Any<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction>(),
            Arg.Do<IReadOnlyList<JobWakeup>>(wakeups => scheduledIds = wakeups.Select(wakeup => wakeup.JobId).ToList()),
            Arg.Any<CancellationToken>());

        // Act
        var jobIds = await _queue.EnqueueManyAsync(
            [Request("A"), Request("B")],
            TestContext.Current.CancellationToken);

        // Assert — the rows were saved before scheduling, so every trigger names a real id.
        scheduledIds.Should().Equal(jobIds);
        jobIds.Should().OnlyContain(id => id != 0);
    }

    [Fact]
    public async Task EnqueueAsync_NodeMayNotStoreTriggers_ThrowsBeforeWritingRows()
    {
        // Arrange — refused before the transaction opens, so it never holds a second connection while one is open.
        _wakeup
            .PrepareAsync(Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("Refused.")));

        // Act
        var act = () => _queue.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();
        await _wakeup.DidNotReceiveWithAnyArgs().ScheduleAndCommitAsync(default!, default!, Arg.Any<CancellationToken>());
        (await _dbContext.BackgroundJobs.CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task EnqueueAsync_SchedulingFails_Throws()
    {
        // Arrange
        _wakeup
            .ScheduleAndCommitAsync(default!, default!, Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("Scheduling failed.")));
        var metrics = Substitute.For<IJobMetrics>();
        var queue = QueueWith(_dbContext, metrics);

        // Act
        var act = () => queue.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        // Assert — a job that could not be scheduled was not enqueued, so the caller must know.
        await act.Should().ThrowAsync<InvalidOperationException>();
        metrics.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task EnqueueManyAsync_KeyRepeatedInBatch_InsertsOneRowForBoth()
    {
        // Arrange
        var keyed = Request("A") with { DedupKey = "42:A" };

        // Act
        var jobIds = await _queue.EnqueueManyAsync([keyed, keyed], TestContext.Current.CancellationToken);

        // Assert
        jobIds[0].Should().Be(jobIds[1]);
        (await _dbContext.BackgroundJobs.CountAsync(TestContext.Current.CancellationToken)).Should().Be(1);
    }

    [Fact]
    public async Task EnqueueManyAsync_SameKeyForSystemAndTenant_InsertsOneJobEach()
    {
        // Arrange — a dedup key is unique within a scope, so the system's key never collides with a tenant's.
        var tenantJob = Request("A") with { DedupKey = "42:A" };
        var systemJob = tenantJob with { Scope = JobScope.System };

        // Act
        var jobIds = await _queue.EnqueueManyAsync([tenantJob, systemJob], TestContext.Current.CancellationToken);

        // Assert
        jobIds[0].Should().NotBe(jobIds[1]);
        (await _dbContext.BackgroundJobs.CountAsync(TestContext.Current.CancellationToken)).Should().Be(2);
    }

    [Fact]
    public async Task EnqueueAsync_SystemKeyAlreadyEnqueued_ReturnsExistingId()
    {
        // Arrange
        var systemJob = new BackgroundJobRequest("A", """{"formId":"1"}""", JobScope.System, DedupKey: "42:A");
        var existingId = await _queue.EnqueueAsync(systemJob, TestContext.Current.CancellationToken);

        // Act
        var jobId = await _queue.EnqueueAsync(systemJob, TestContext.Current.CancellationToken);

        // Assert
        jobId.Should().Be(existingId);
    }

    [Fact]
    public async Task EnqueueAsync_KeyAlreadyEnqueued_ReturnsExistingIdAndSchedulesNothing()
    {
        // Arrange
        var keyed = Request("A") with { DedupKey = "42:A" };
        var existingId = await _queue.EnqueueAsync(keyed, TestContext.Current.CancellationToken);
        _wakeup.ClearReceivedCalls();

        // Act
        var jobId = await _queue.EnqueueAsync(keyed, TestContext.Current.CancellationToken);

        // Assert
        jobId.Should().Be(existingId);
        _wakeup.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task EnqueueManyAsync_MetricsRegistered_RecordsEnqueuedPerJob()
    {
        // Arrange
        var metrics = Substitute.For<IJobMetrics>();
        var queue = QueueWith(_dbContext, metrics);

        // Act
        await queue.EnqueueManyAsync(
            [Request("A"), Request("B"), Request("A")],
            TestContext.Current.CancellationToken);

        // Assert
        metrics.Received(2).Record(JobLifecycleEvent.Enqueued, "A");
        metrics.Received(1).Record(JobLifecycleEvent.Enqueued, "B");
    }

    [Fact]
    public async Task EnqueueAsync_MetricsThrows_DoesNotSurface()
    {
        // Arrange
        var metrics = Substitute.For<IJobMetrics>();
        metrics
            .When(substitute => substitute.Record(Arg.Any<JobLifecycleEvent>(), Arg.Any<string>()))
            .Throw(new InvalidOperationException("Recording failed."));
        var queue = QueueWith(_dbContext, metrics);

        // Act
        var act = () => queue.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        // Assert — the rows are committed, so a failing sink must not change what the caller gets.
        var jobId = (await act.Should().NotThrowAsync()).Subject;
        (await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken)).Id.Should().Be(jobId);
    }

    [Fact]
    public async Task EnqueueAsync_SaveFails_RecordsNothing()
    {
        // Arrange
        var options = TestJobsDbContext.InMemoryOptions(new FailingSaveInterceptor());
        await using var failingContext = new TestJobsDbContext(options, new FixedTenantContext(0));
        var metrics = Substitute.For<IJobMetrics>();
        var queue = QueueWith(failingContext, metrics);

        // Act
        var act = () => queue.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<DbUpdateException>();
        metrics.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void IsDedupKeyCollision_SqlServer2601OnDedupIndex_ReturnsTrue()
    {
        // Arrange — SQL Server reports a duplicate in a unique index as 2601, naming the index only in the message.
        var exception = SaveFailure(SqlServerExceptions.WithMessage(DuplicateInIndex("IX_BackgroundJobs_DedupKey"), 2601));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeTrue();
    }

    [Fact]
    public void IsDedupKeyCollision_SqlServer2627OnDedupIndex_ReturnsTrue()
    {
        // Arrange
        var exception = SaveFailure(SqlServerExceptions.WithMessage(
            "Violation of UNIQUE KEY constraint 'IX_BackgroundJobs_DedupKey'. Cannot insert duplicate key in object " +
            "'jobs.BackgroundJobs'. The duplicate key value is (5, Probe, k1).",
            2627));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeTrue();
    }

    [Theory]
    [InlineData(
        "Eine Zeile mit doppeltem Schlüssel kann in das jobs.BackgroundJobs-Objekt mit dem eindeutigen " +
        "IX_BackgroundJobs_DedupKey-Index nicht eingefügt werden. Der doppelte Schlüsselwert ist (5, Probe, k1).")]
    [InlineData(
        "Impossible d'insérer une ligne de clé en double dans l'objet « jobs.BackgroundJobs » avec un index unique " +
        "« IX_BackgroundJobs_DedupKey ». La valeur de clé dupliquée est (5, Probe, k1).")]
    public void IsDedupKeyCollision_SqlServer2601OnDedupIndexInAnotherLanguage_ReturnsTrue(string message)
    {
        // Arrange — a server in another language quotes the index name differently, or not at all.
        var exception = SaveFailure(SqlServerExceptions.WithMessage(message, 2601));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeTrue();
    }

    [Fact]
    public void IsDedupKeyCollision_SqlServerCollisionAfterAnotherError_ReturnsTrue()
    {
        // Arrange — one exception carries every error the batch raised, and the collision need not be the first.
        var exception = SaveFailure(SqlServerExceptions.WithErrors(
            (3621, "The statement has been terminated."),
            (2601, DuplicateInIndex("IX_BackgroundJobs_DedupKey"))));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeTrue();
    }

    [Fact]
    public void IsDedupKeyCollision_SqlServer2601OnIndexWhoseNameExtendsTheDedupIndex_ReturnsFalse()
    {
        // Arrange — the name is matched as a whole word, so a later index named after it is not mistaken for it.
        var exception = SaveFailure(SqlServerExceptions.WithMessage(DuplicateInIndex("IX_BackgroundJobs_DedupKeyV2"), 2601));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeFalse();
    }

    [Fact]
    public void IsDedupKeyCollision_SqlServer2601OnOtherIndex_ReturnsFalse()
    {
        // Arrange
        var exception = SaveFailure(SqlServerExceptions.WithMessage(DuplicateInIndex("IX_Other"), 2601));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeFalse();
    }

    [Fact]
    public void IsDedupKeyCollision_SqlServerOtherError_ReturnsFalse()
    {
        // Arrange — a foreign key or check failure that happens to mention the index is still not a duplicate.
        var exception = SaveFailure(SqlServerExceptions.WithMessage(
            "The INSERT statement conflicted with the CHECK constraint near 'IX_BackgroundJobs_DedupKey'.", 547));

        // Act
        var collision = BackgroundJobQueue.IsDedupKeyCollision(exception);

        // Assert
        collision.Should().BeFalse();
    }

    private static DbUpdateException SaveFailure(Exception cause) => new("The save failed.", cause);

    private static string DuplicateInIndex(string indexName) =>
        $"Cannot insert duplicate key row in object 'jobs.BackgroundJobs' with unique index '{indexName}'. " +
        "The duplicate key value is (5, Probe, k1).";

    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("The save failed.");
    }
}
