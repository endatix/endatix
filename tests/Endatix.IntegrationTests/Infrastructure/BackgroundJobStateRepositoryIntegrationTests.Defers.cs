using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Domain;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The defer write, and the attempt budget once a job has deferred: attempts a defer gave back do not count against
/// it, and the attempt count, which every write is fenced on, never goes down.
/// </summary>
public sealed partial class BackgroundJobStateRepositoryIntegrationTests
{
    [Fact]
    public async Task A_row_a_defer_left_reads_back_as_waiting_on_that_defer_and_not_on_a_newer_attempt()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        await ClearJobsAsync(context, token);
        var id = await SeedAsync(context, token, status: JobStatus.Processing, attemptCount: 2, startedAt: Earlier);
        var repository = RepositoryOf(context);
        var until = Now.AddMinutes(15);
        await repository.TryDeferAsync(new AttemptRef(new(id, KnownJobType), 2), until, token);

        // Act
        var row = await repository.ReadAttemptAsync(id, token);

        // Assert
        DeferredWait.LeftBy(2, row).Should().Be(new DeferredWait(2, until));
        DeferredWait.LeftBy(1, row).Should().BeNull();
    }

    [Fact]
    public async Task TryDeferAsync_ProcessingRow_WaitsAsPendingWithTheAttemptGivenBack()
    {
        // Arrange — the attempt before this one left an error.
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        await ClearJobsAsync(context, token);
        var id = await SeedAsync(
            context, token, status: JobStatus.Processing, attemptCount: 2, startedAt: Earlier, errorMessage: RetryMessage);
        var repository = RepositoryOf(context);
        var until = Now.AddMinutes(15);

        // Act
        var stale = await repository.TryDeferAsync(new AttemptRef(new(id, KnownJobType), 1), until, token);
        var deferred = await repository.TryDeferAsync(new AttemptRef(new(id, KnownJobType), 2), until, token);

        // Assert
        stale.Should().BeFalse();
        deferred.Should().BeTrue();
        var row = await ReadAsync(context, id, token);
        row.Status.Should().Be(JobStatus.Pending);
        row.AttemptCount.Should().Be(2);
        row.DeferCount.Should().Be(1);
        row.NextAttemptAt.Should().Be(until);
        row.StartedAt.Should().Be(Earlier);
        row.ErrorMessage.Should().Be(RetryMessage);
    }

    [Fact]
    public async Task Recovery_of_a_row_whose_defers_leave_it_attempts_reclaims_instead_of_dead_lettering()
    {
        // Arrange — a run died on the third claim of a job that deferred once: two attempts spent of three.
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        await ClearJobsAsync(context, token);
        var id = await SeedAsync(context, token, status: JobStatus.Processing, attemptCount: KnownMaxAttempts);
        await DeferredOnceAsync(context, id, token);
        var job = new ReclaimableJob(id, KnownJobType);
        var repository = RepositoryOf(context);

        // Act
        var spent = await repository.TryDeadLetterSpentAsync(new AttemptRef(job, KnownMaxAttempts), FailureAt(FailureMessage), token);
        var reclaimed = await repository.TryClaimAsync(new JobClaim(job, Now, KnownMaxAttempts, Recovering: true), token);

        // Assert
        spent.Should().BeFalse();
        reclaimed!.AttemptCount.Should().Be(KnownMaxAttempts + 1);
        reclaimed.SpentAttempts.Should().Be(KnownMaxAttempts);
        (await ReadAsync(context, id, token)).Status.Should().Be(JobStatus.Processing);
    }

    [Fact]
    public async Task RecordFailedAttemptAsync_AfterADefer_CountsOnlyTheSpentAttempts()
    {
        // Arrange — the third claim of a job that deferred once fails.
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        await ClearJobsAsync(context, token);
        var id = await SeedAsync(context, token, status: JobStatus.Processing, attemptCount: KnownMaxAttempts);
        await DeferredOnceAsync(context, id, token);
        var repository = RepositoryOf(context);
        var nextAttemptAt = Now.AddSeconds(30);

        // Act
        var recorded = await repository.RecordFailedAttemptAsync(
            new AttemptRef(new(id, KnownJobType), KnownMaxAttempts),
            new RetryableFailure(FailureAt(RetryMessage), KnownMaxAttempts, nextAttemptAt, DeferCount: 1),
            token);

        // Assert — two attempts spent of three, so the job is retried, not dead-lettered.
        recorded.Should().BeTrue();
        var row = await ReadAsync(context, id, token);
        row.Status.Should().Be(JobStatus.Retrying);
        row.NextAttemptAt.Should().Be(nextAttemptAt);
    }

    [PostgreSqlSpecificFact]
    public async Task TryClaimAsync_DeferredSinceRead_ReturnsNull()
    {
        // Arrange — PostgreSQL-only, as TryClaimAsync_AttemptCountChangedSinceRead_ReturnsNull.
        var cancellationToken = TestContext.Current.CancellationToken;

        // Act
        var race = await ClaimWhileRowMovesOnAsync(PostgreSqlRowLock, Deferred, cancellationToken);

        // Assert — a defer leaves the attempt count as it was; a claim that matched it would carry a stale defer count.
        ShouldHaveLostTheClaimToADefer(race);
    }

    [Fact]
    [Trait("DbSpecific", "SqlServer")]
    public async Task TryClaimAsync_SqlServerDeferredSinceRead_ReturnsNull()
    {
        // Arrange — SQL Server-only, as TryClaimAsync_SqlServerAttemptCountChangedSinceRead_ReturnsNull.
        Assert.SkipWhen(fixture.Provider != TestDatabaseProvider.SqlServer, "Uses SQL Server-specific SQL.");
        var cancellationToken = TestContext.Current.CancellationToken;

        // Act
        var race = await ClaimWhileRowMovesOnAsync(SqlServerRowLock, Deferred, cancellationToken);

        // Assert
        ShouldHaveLostTheClaimToADefer(race);
    }

    // A defer as the runtime writes it: back to Pending, the attempt given back.
    private static void Deferred(UpdateSettersBuilder<BackgroundJob> setters) => setters
        .SetProperty(row => row.Status, JobStatus.Pending)
        .SetProperty(row => row.DeferCount, row => row.DeferCount + 1);

    private static void ShouldHaveLostTheClaimToADefer(ClaimRace race)
    {
        race.Claimed.Should().BeNull();
        race.Job.Status.Should().Be(JobStatus.Pending);
        race.Job.AttemptCount.Should().Be(0);
        race.Job.DeferCount.Should().Be(1);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_dead_letter_of_a_deferring_attempt_counts_its_defer_and_any_other_does_not(bool deferred, int deferCount)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        var id = await SeedAsync(context, token, status: JobStatus.Processing, attemptCount: 1, startedAt: Earlier);
        var repository = RepositoryOf(context);
        var seen = new UnfinishedRow(new(id, KnownJobType), JobStatus.Processing, 1) { Deferred = deferred };

        // Act
        var deadLettered = await repository.TryDeadLetterAsync(seen, FailureAt(FailureMessage), token);

        // Assert
        deadLettered.Should().BeTrue();
        var row = await ReadAsync(context, id, token);
        row.Status.Should().Be(JobStatus.DeadLettered);
        row.DeferCount.Should().Be(deferCount);
    }

    private static Task DeferredOnceAsync(IJobsDbContext context, long jobId, CancellationToken cancellationToken) =>
        context.BackgroundJobs
            .Where(row => row.Id == jobId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DeferCount, 1), cancellationToken);
}
