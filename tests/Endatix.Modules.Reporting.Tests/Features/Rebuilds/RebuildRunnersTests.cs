using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

public sealed class RebuildRunnersTests
{
    private const long JOB_ID = 501;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();
    private readonly IBackgroundJobQueue _queue = Substitute.For<IBackgroundJobQueue>();
    private readonly ISubmissionBackfillProcessor _backfill = Substitute.For<ISubmissionBackfillProcessor>();

    public RebuildRunnersTests()
    {
        _queue.EnqueueAsync(Arg.Any<BackgroundJobRequest>(), Arg.Any<CancellationToken>()).Returns(JOB_ID);
    }

    [Fact]
    public async Task Queued_StartAsync_EnqueuesTheRunOnceByItsKeyAndRecordsTheJob()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(userId: 7), Ct);
        await using var db = _store.Open();
        QueuedRebuildRunner runner = new(_queue, db);

        // Act
        await runner.StartAsync(RebuildQueries.RefOf(rebuild), Ct);

        // Assert
        await _queue.Received(1).EnqueueAsync(
            Arg.Is<BackgroundJobRequest>(request =>
                request.JobType == RebuildPayload.JobType
                && request.CreatedByUserId == 7
                && request.DedupKey == $"{rebuild.Id}:run:1"
                && request.PayloadJson == BackgroundJobPayloadSerializer.Serialize(
                    new RebuildPayload(RebuildTestDb.FORM_ID, rebuild.Id, 1))),
            Ct);
        (await _store.ReadAsync(rebuild.Id, Ct)).JobId.Should().Be(JOB_ID);
        runner.Queues.Should().BeTrue();
    }

    [Fact]
    public async Task Queued_StartAsync_WhenTheRebuildIsGone_EnqueuesNothing()
    {
        // Arrange
        await using var db = _store.Open();
        QueuedRebuildRunner runner = new(_queue, db);

        // Act
        await runner.StartAsync(new RebuildRef(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, 99, 1), Ct);

        // Assert
        await _queue.DidNotReceive().EnqueueAsync(Arg.Any<BackgroundJobRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Queued_StartAsync_WhenTheJobMovedTheRebuildFirst_KeepsTheJobsWrite()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        _queue.EnqueueAsync(Arg.Any<BackgroundJobRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var job = _store.Open();
                (await job.ReportingRebuilds.FindAsync([rebuild.Id], Ct))!.BeginRunning(DateTime.UtcNow);
                await job.SaveChangesAsync(Ct);
                return JOB_ID;
            });
        await using var db = _store.Open();
        QueuedRebuildRunner runner = new(_queue, db);

        // Act
        await runner.StartAsync(RebuildQueries.RefOf(rebuild), Ct);

        // Assert
        var saved = await _store.ReadAsync(rebuild.Id, Ct);
        saved.Status.Should().Be(ReportingRebuildStatus.Running);
        saved.JobId.Should().BeNull();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task Queued_HealAsync_EnqueuesOnlyAQueuedRebuildWithNoJob()
    {
        // Arrange
        var lost = await _store.AddAsync(RebuildTestDb.New(), Ct);
        var queued = RebuildTestDb.New(formId: RebuildTestDb.FORM_ID + 1);
        queued.RecordJob(9);
        await _store.AddAsync(queued, Ct);
        var running = RebuildTestDb.New(formId: RebuildTestDb.FORM_ID + 2);
        running.BeginRunning(DateTime.UtcNow);
        await _store.AddAsync(running, Ct);
        await using var db = _store.Open();
        QueuedRebuildRunner runner = new(_queue, db);

        // Act
        foreach (var rebuild in new[] { lost, queued, running })
        {
            await runner.HealAsync(rebuild, Ct);
        }

        // Assert
        await _queue.Received(1).EnqueueAsync(Arg.Any<BackgroundJobRequest>(), Arg.Any<CancellationToken>());
        await _queue.Received(1).EnqueueAsync(
            Arg.Is<BackgroundJobRequest>(request => request.DedupKey == $"{lost.Id}:run:1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Queued_AbandonAsync_LeavesTheRebuildForTheHeal()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        await using var db = _store.Open();

        // Act
        await new QueuedRebuildRunner(_queue, db).AbandonAsync(RebuildQueries.RefOf(rebuild));

        // Assert
        (await _store.ReadAsync(rebuild.Id, Ct)).Status.Should().Be(ReportingRebuildStatus.Queued);
    }

    [Fact]
    public async Task Inline_StartAsync_WhenTheRunFails_StopsTheRebuildSoItResumes()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        _backfill.BackfillFormAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns<SubmissionBackfillResult>(_ => throw new InvalidOperationException("page failed"));
        var runner = Inline();

        // Act
        var start = () => runner.StartAsync(RebuildQueries.RefOf(rebuild), Ct);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>();
        (await _store.ReadAsync(rebuild.Id, Ct)).Resumable.Should().BeTrue();
        runner.Queues.Should().BeFalse();
    }

    [Fact]
    public async Task Inline_AbandonAsync_StopsTheRebuild_AndHealDoesNothing()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        var runner = Inline();

        // Act
        await runner.HealAsync(rebuild, Ct);
        var healed = await _store.ReadAsync(rebuild.Id, Ct);
        await runner.AbandonAsync(RebuildQueries.RefOf(rebuild));

        // Assert
        healed.Status.Should().Be(ReportingRebuildStatus.Queued);
        (await _store.ReadAsync(rebuild.Id, Ct)).Resumable.Should().BeTrue();
    }

    [Fact]
    public async Task JobHandler_RunsThePayloadsRunInTheJobsTenant()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(scopes: [ReportingRebuildScopes.Completed]), Ct);
        _backfill.BackfillFormAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns(new SubmissionBackfillResult(RebuildTestDb.FORM_ID, 1, 1, 0, 0, false, null, []));
        RebuildJobHandler handler = new(Run(), NullLogger<RebuildJobHandler>.Instance);
        BackgroundJobContext job = new(
            JOB_ID,
            RebuildPayload.JobType,
            RebuildTestDb.TENANT_ID,
            BackgroundJobPayloadSerializer.Serialize(new RebuildPayload(RebuildTestDb.FORM_ID, rebuild.Id, 1)),
            2);

        // Act
        var result = await handler.ExecuteAsync(job, Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        (await _store.ReadAsync(rebuild.Id, Ct)).Status.Should().Be(ReportingRebuildStatus.Completed);
    }

    [Fact]
    public void AddReportingRebuilds_RegistersTheRunTheRunnerTheSweepAndTheJob()
    {
        // Arrange
        ServiceCollection services = new();

        // Act
        services.AddReportingRebuilds();

        // Assert
        services.Should().Contain(service => service.ServiceType == typeof(RebuildRun));
        services.Should().Contain(service => service.ServiceType == typeof(RebuildSweep));
        services.Should().Contain(service => service.ServiceType == typeof(IRebuildRunner));
        services.Should().Contain(service =>
            service.ServiceType == typeof(IHostedService) && service.ImplementationType == typeof(RebuildSweepService));
        services.Should().Contain(service =>
            service.ServiceType == typeof(RebuildJobHandler) || service.ImplementationType == typeof(RebuildJobHandler));
    }

    [Fact]
    public void AddReportingRebuilds_WithoutAJobQueue_RunsInline()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IDateTimeProvider>());
        services.AddReportingRebuilds();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var runner = scope.ServiceProvider.GetRequiredService<IRebuildRunner>();

        // Assert
        runner.Should().BeOfType<InlineRebuildRunner>();
    }

    private InlineRebuildRunner Inline() => new(Run());

    private RebuildRun Run()
    {
        var clock = Substitute.For<IDateTimeProvider>();
        clock.Now.Returns(DateTimeOffset.UtcNow);
        return new RebuildRun(
            _store.Scopes(services => services.AddSingleton(_backfill)),
            clock,
            NullLogger<RebuildRun>.Instance);
    }
}
