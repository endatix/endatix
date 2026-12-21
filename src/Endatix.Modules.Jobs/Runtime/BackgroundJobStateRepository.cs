using Ardalis.GuardClauses;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Domain;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Jobs.Runtime;

/// <inheritdoc cref="IBackgroundJobStateRepository" />
internal sealed class BackgroundJobStateRepository(
    IJobsDbContext dbContext,
    ILogger<BackgroundJobStateRepository> logger) : IBackgroundJobStateRepository
{
    // The column is varchar(2048); a longer message is cut so recording a failure cannot itself fail.
    internal const int ErrorMessageMaxLength = 2048;

    public async Task<ClaimedJob?> TryClaimAsync(JobClaim claim, CancellationToken cancellationToken = default)
    {
        var observed = await ReadJobAsync(claim.Job, cancellationToken);
        if (observed is null)
        {
            await ReportOtherTypeAsync(claim.Job, cancellationToken);
            return null;
        }

        // A recovered run finds the row still Processing under the claim of the run that died; it takes a new
        // attempt fenced on the one it saw, so a run that was only presumed dead can no longer record anything.
        var claimed = claim.Recovering && observed.Status == JobStatus.Processing
            ? await TryReclaimAtAttemptAsync(claim, observed.AttemptCount, cancellationToken)
            : await TryClaimAsSeenAsync(claim, observed, cancellationToken);

        return claimed
            ? observed with { AttemptCount = observed.AttemptCount + 1, Status = JobStatus.Processing }
            : null;
    }

    public Task<bool> TryCompleteAsync(
        AttemptRef attempt,
        JobFinish finish,
        CancellationToken cancellationToken = default) =>
        UpdateFencedAsync(
            attempt,
            setters => setters
                .SetProperty(job => job.Status, JobStatus.Completed)
                .SetProperty(job => job.ProgressPercentage, 100)
                .SetProperty(job => job.CompletedAt, (DateTime?)finish.UtcNow)
                .SetProperty(job => job.ExpiresAt, job => job.ExpiresAt ?? finish.ExpiresAt)
                // A success must not keep showing an earlier attempt's failure.
                .SetProperty(job => job.ErrorMessage, (string?)null),
            cancellationToken);

    public Task<bool> TryFailAsync(
        AttemptRef attempt,
        AttemptFailure failure,
        CancellationToken cancellationToken = default)
    {
        var message = StorableErrorMessage(failure.ErrorMessage);

        return UpdateFencedAsync(
            attempt,
            setters => setters
                .SetProperty(job => job.Status, JobStatus.Failed)
                .SetProperty(job => job.ErrorMessage, message)
                .SetProperty(job => job.CompletedAt, (DateTime?)failure.UtcNow)
                .SetProperty(job => job.ExpiresAt, job => job.ExpiresAt ?? failure.ExpiresAt),
            cancellationToken);
    }

    // The attempt count stays as it is: no attempt is started, so none is counted. Deferred attempts were given back,
    // so they do not count towards the last one.
    public async Task<bool> TryDeadLetterSpentAsync(
        AttemptRef lastAttempt,
        AttemptFailure failure,
        CancellationToken cancellationToken = default)
    {
        var message = StorableErrorMessage(failure.ErrorMessage);
        var affected = await MatchingJob(lastAttempt.Job)
            .Where(job => job.Status == JobStatus.Processing
                && job.AttemptCount - job.DeferCount >= lastAttempt.AttemptCount)
            .ExecuteUpdateAsync(DeadLetteredSetters(message, failure), cancellationToken);

        return affected == 1;
    }

    // The attempt count stays as it is: no attempt is started, so none is counted.
    public async Task<bool> TryDeadLetterAsync(
        UnfinishedRow seen,
        AttemptFailure failure,
        CancellationToken cancellationToken = default)
    {
        var deadLettered = DeadLetteredSetters(StorableErrorMessage(failure.ErrorMessage), failure);
        var affected = await MatchingJob(seen.Job)
            .Where(job => job.Status == seen.Status && job.AttemptCount == seen.AttemptCount)
            .ExecuteUpdateAsync(seen.Deferred ? CountingTheDefer(deadLettered) : deadLettered, cancellationToken);

        return affected == 1;
    }

    public Task<bool> RecordFailedAttemptAsync(
        AttemptRef attempt,
        RetryableFailure failure,
        CancellationToken cancellationToken = default) =>
        UpdateFencedAsync(attempt, FailedAttemptSetters(attempt.AttemptCount, failure), cancellationToken);

    // The defer count goes up instead of the attempt count going down, so the attempt count only ever grows and no
    // fenced write of an earlier attempt can match the row again. The error an earlier attempt left stays.
    public Task<bool> TryDeferAsync(
        AttemptRef attempt,
        DateTime nextAttemptAt,
        CancellationToken cancellationToken = default) =>
        UpdateFencedAsync(
            attempt,
            setters => setters
                .SetProperty(job => job.Status, JobStatus.Pending)
                .SetProperty(job => job.DeferCount, job => job.DeferCount + 1)
                .SetProperty(job => job.NextAttemptAt, nextAttemptAt),
            cancellationToken);

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        dbContext.Database.BeginTransactionAsync(cancellationToken);

    public async Task<ClaimedJob?> ReadJobAsync(ReclaimableJob job, CancellationToken cancellationToken = default) =>
        await MatchingJob(job)
            .AsNoTracking()
            .Select(row => new ClaimedJob(
                row.Id,
                row.JobType,
                row.TenantId,
                row.PayloadJson,
                row.AttemptCount,
                row.TraceId,
                row.Status,
                row.DeferCount))
            .FirstOrDefaultAsync(cancellationToken);

    // Nothing else tells an operator why a firing whose job type differs from the stored job's did nothing.
    private async Task ReportOtherTypeAsync(ReclaimableJob expected, CancellationToken cancellationToken)
    {
        var storedType = await dbContext.BackgroundJobs
            .AsNoTracking()
            .Where(job => job.Id == expected.JobId)
            .Select(job => job.JobType)
            .FirstOrDefaultAsync(cancellationToken);
        if (storedType is not null)
        {
            logger.LogWarning(
                "A firing of background job type {JobType} does not match stored job {JobId} of type {StoredJobType} and was skipped",
                expected.JobType,
                expected.JobId,
                storedType);
        }
    }

    // Only a claim changes the attempt count, so a claim that landed after the caller's read matches nothing. A defer
    // that landed after it leaves the attempt count as it was, so the defer count is matched too: the claim returns the
    // row as it read it, and the budget and the handler's attempt number are worked out from that.
    private async Task<bool> TryClaimAsSeenAsync(
        JobClaim claim,
        ClaimedJob seen,
        CancellationToken cancellationToken)
    {
        var affected = await MatchingJob(claim.Job)
            .Where(job => job.AttemptCount == seen.AttemptCount
                && job.DeferCount == seen.DeferCount
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Retrying))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(job => job.Status, JobStatus.Processing)
                    .SetProperty(job => job.AttemptCount, job => job.AttemptCount + 1)
                    // When the job began, not the current attempt, so a retry keeps it.
                    .SetProperty(job => job.StartedAt, job => job.StartedAt ?? claim.UtcNow),
                cancellationToken);

        return affected == 1;
    }

    // The budget is in the predicate: a competing recovery may have started the last attempt since the spent check.
    private async Task<bool> TryReclaimAtAttemptAsync(
        JobClaim claim,
        int seenAttemptCount,
        CancellationToken cancellationToken)
    {
        var affected = await MatchingJob(claim.Job)
            .Where(job => job.AttemptCount == seenAttemptCount
                && job.AttemptCount - job.DeferCount < claim.MaxAttempts
                && job.Status == JobStatus.Processing)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(job => job.AttemptCount, job => job.AttemptCount + 1),
                cancellationToken);

        return affected == 1;
    }

    public async Task<JobStatus?> ReadStatusAsync(long jobId, CancellationToken cancellationToken = default) =>
        await dbContext.BackgroundJobs
            .AsNoTracking()
            .Where(job => job.Id == jobId)
            .Select(job => (JobStatus?)job.Status)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<JobAttemptState?> ReadAttemptAsync(long jobId, CancellationToken cancellationToken = default) =>
        await dbContext.BackgroundJobs
            .AsNoTracking()
            .Where(job => job.Id == jobId)
            .Select(job => new JobAttemptState(job.Status, job.AttemptCount, job.NextAttemptAt))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<int> DeleteExpiredAsync(DateTime utcNow, int batchSize, CancellationToken cancellationToken = default) =>
        await dbContext.BackgroundJobs
            .Where(job => (job.Status == JobStatus.Completed
                    || job.Status == JobStatus.Failed
                    || job.Status == JobStatus.DeadLettered
                    || job.Status == JobStatus.Canceled)
                && job.ExpiresAt != null
                && job.ExpiresAt < utcNow)
            .OrderBy(job => job.ExpiresAt)
            .Take(batchSize)
            .ExecuteDeleteAsync(cancellationToken);

    // Neither branch changes the attempt count: the claim that started the attempt consumed it.
    private static Action<UpdateSettersBuilder<BackgroundJob>> FailedAttemptSetters(
        int claimedAttempt,
        RetryableFailure failure)
    {
        var message = StorableErrorMessage(failure.Failure.ErrorMessage);
        if (claimedAttempt - failure.DeferCount >= failure.MaxAttempts)
        {
            return DeadLetteredSetters(message, failure.Failure);
        }

        var nextAttemptAt = failure.NextAttemptAt;
        return setters => setters
            .SetProperty(job => job.ErrorMessage, message)
            .SetProperty(job => job.Status, JobStatus.Retrying)
            .SetProperty(job => job.NextAttemptAt, nextAttemptAt);
    }

    private static Action<UpdateSettersBuilder<BackgroundJob>> CountingTheDefer(Action<UpdateSettersBuilder<BackgroundJob>> setters) =>
        builder => setters(builder.SetProperty(job => job.DeferCount, job => job.DeferCount + 1));

    private static Action<UpdateSettersBuilder<BackgroundJob>> DeadLetteredSetters(string message, AttemptFailure failure)
    {
        var utcNow = failure.UtcNow;
        var expiresAt = failure.ExpiresAt;
        return setters => setters
            .SetProperty(job => job.ErrorMessage, message)
            .SetProperty(job => job.Status, JobStatus.DeadLettered)
            .SetProperty(job => job.CompletedAt, (DateTime?)utcNow)
            .SetProperty(job => job.ExpiresAt, job => job.ExpiresAt ?? expiresAt);
    }

    private async Task<bool> UpdateFencedAsync(
        AttemptRef attempt,
        Action<UpdateSettersBuilder<BackgroundJob>> setters,
        CancellationToken cancellationToken)
    {
        var fenced = MatchingJob(attempt.Job)
            .Where(job => job.Status == JobStatus.Processing
                && job.AttemptCount == attempt.AttemptCount);

        return await fenced.ExecuteUpdateAsync(setters, cancellationToken) == 1;
    }

    // A non-space suffix preserves trailing spaces in the SQL Server binary collation's padded equality.
    private IQueryable<BackgroundJob> MatchingJob(ReclaimableJob expected) =>
        dbContext.BackgroundJobs.Where(job => job.Id == expected.JobId && job.JobType + "#" == expected.JobType + "#");

    // Rejected like the entity's own failure transitions, then cut to fit the column.
    private static string StorableErrorMessage(string errorMessage)
    {
        Guard.Against.NullOrWhiteSpace(errorMessage);

        return errorMessage.Length <= ErrorMessageMaxLength ? errorMessage : errorMessage[..ErrorMessageMaxLength];
    }
}
