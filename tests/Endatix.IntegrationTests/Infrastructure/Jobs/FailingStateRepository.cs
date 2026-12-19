using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests.Infrastructure.Jobs;

/// <summary>How many outcome writes and claims still fail, shared by every scope of a test node.</summary>
internal sealed class StateRepositoryFailures(int completions = 0, int claims = 0)
{
    private int _completions = completions;
    private int _claims = claims;
    private int _fails;
    private int _failedAttempts;

    /// <summary>The completion failures not yet spent.</summary>
    public int CompletionsRemaining => Math.Max(0, Volatile.Read(ref _completions));

    /// <summary>How many writes of a failure the handler returned still fail.</summary>
    public int Fails
    {
        get => Math.Max(0, Volatile.Read(ref _fails));
        init => _fails = value;
    }

    /// <summary>How many writes of an attempt that threw still fail.</summary>
    public int FailedAttempts
    {
        get => Math.Max(0, Volatile.Read(ref _failedAttempts));
        init => _failedAttempts = value;
    }

    public bool TryConsumeCompletion() => Interlocked.Decrement(ref _completions) >= 0;

    public bool TryConsumeClaim() => Interlocked.Decrement(ref _claims) >= 0;

    public bool TryConsumeFail() => Interlocked.Decrement(ref _fails) >= 0;

    public bool TryConsumeFailedAttempt() => Interlocked.Decrement(ref _failedAttempts) >= 0;
}

/// <summary>
/// The real state repository, except that its outcome writes and claims throw while
/// <see cref="StateRepositoryFailures"/> has failures of that kind left, as they would while the database is
/// unreachable.
/// </summary>
internal sealed class FailingStateRepository(IBackgroundJobStateRepository inner, StateRepositoryFailures failures)
    : IBackgroundJobStateRepository
{
    public static void Register(IServiceCollection services, StateRepositoryFailures failures)
    {
        services.AddSingleton(failures);
        services.AddScoped<IBackgroundJobStateRepository>(provider => new FailingStateRepository(
            new BackgroundJobStateRepository(
                provider.GetRequiredService<IJobsDbContext>(),
                provider.GetRequiredService<ILogger<BackgroundJobStateRepository>>()),
            provider.GetRequiredService<StateRepositoryFailures>()));
    }

    public Task<bool> TryCompleteAsync(AttemptRef attempt, JobFinish finish, CancellationToken cancellationToken = default) =>
        failures.TryConsumeCompletion()
            ? throw new TimeoutException("The database did not answer.")
            : inner.TryCompleteAsync(attempt, finish, cancellationToken);

    public Task<ClaimedJob?> TryClaimAsync(JobClaim claim, CancellationToken cancellationToken = default) =>
        failures.TryConsumeClaim()
            ? throw new TimeoutException("The database did not answer.")
            : inner.TryClaimAsync(claim, cancellationToken);

    public Task<JobStatus?> ReadStatusAsync(long jobId, CancellationToken cancellationToken = default) =>
        inner.ReadStatusAsync(jobId, cancellationToken);

    public Task<JobAttemptState?> ReadAttemptAsync(long jobId, CancellationToken cancellationToken = default) =>
        inner.ReadAttemptAsync(jobId, cancellationToken);

    public Task<int> DeleteExpiredAsync(DateTime utcNow, int batchSize, CancellationToken cancellationToken = default) =>
        inner.DeleteExpiredAsync(utcNow, batchSize, cancellationToken);

    public Task<bool> TryFailAsync(AttemptRef attempt, AttemptFailure failure, CancellationToken cancellationToken = default) =>
        failures.TryConsumeFail()
            ? throw new TimeoutException("The database did not answer.")
            : inner.TryFailAsync(attempt, failure, cancellationToken);

    public Task<bool> TryDeadLetterSpentAsync(
        AttemptRef lastAttempt, AttemptFailure failure, CancellationToken cancellationToken = default) =>
        inner.TryDeadLetterSpentAsync(lastAttempt, failure, cancellationToken);

    public Task<bool> TryDeadLetterAsync(UnfinishedRow seen, AttemptFailure failure, CancellationToken cancellationToken = default) =>
        inner.TryDeadLetterAsync(seen, failure, cancellationToken);

    public Task<bool> TryDeferAsync(AttemptRef attempt, DateTime nextAttemptAt, CancellationToken cancellationToken = default) =>
        inner.TryDeferAsync(attempt, nextAttemptAt, cancellationToken);

    public Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginTransactionAsync(
        CancellationToken cancellationToken = default) =>
        inner.BeginTransactionAsync(cancellationToken);

    public Task<ClaimedJob?> ReadJobAsync(ReclaimableJob job, CancellationToken cancellationToken = default) =>
        inner.ReadJobAsync(job, cancellationToken);

    public Task<bool> RecordFailedAttemptAsync(
        AttemptRef attempt, RetryableFailure failure, CancellationToken cancellationToken = default) =>
        failures.TryConsumeFailedAttempt()
            ? throw new TimeoutException("The database did not answer.")
            : inner.RecordFailedAttemptAsync(attempt, failure, cancellationToken);
}
