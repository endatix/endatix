using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The defer write, and the attempt budget once a job has deferred: attempts a defer gave back do not count against
/// it, and the attempt count, which every write is fenced on, never goes down.
/// </summary>
public sealed partial class BackgroundJobStateRepositoryIntegrationTests
{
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

    private static Task DeferredOnceAsync(IJobsDbContext context, long jobId, CancellationToken cancellationToken) =>
        context.BackgroundJobs
            .Where(row => row.Id == jobId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DeferCount, 1), cancellationToken);
}
