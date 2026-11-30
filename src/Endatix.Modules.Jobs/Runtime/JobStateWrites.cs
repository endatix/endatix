using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// One attempt of one job: what a fenced write matches the row on, so a caller that lost the job changes nothing.
/// </summary>
internal readonly record struct AttemptRef(long JobId, int AttemptCount);

/// <summary>
/// An unfinished job row as a firing that holds no claim on it last read it: what that firing's write is fenced on, so
/// a row that changed since is left as it is.
/// </summary>
internal readonly record struct UnfinishedRow(long JobId, JobStatus Status, int AttemptCount);

/// <summary>A claim of a job row for a new attempt.</summary>
/// <param name="JobId">The row to claim.</param>
/// <param name="RegisteredJobTypes">The job types this host has handlers for; a row of any other type is left.</param>
/// <param name="UtcNow">When the claim is made.</param>
/// <param name="Recovering">
/// Whether a row still <c>Processing</c> under the attempt it was read at is claimed again, as a recovery does.
/// </param>
internal sealed record JobClaim(
    long JobId,
    IReadOnlyCollection<string> RegisteredJobTypes,
    DateTime UtcNow,
    bool Recovering = false);

/// <summary>
/// When a write finishes a job, and how long the finished row is kept before the retention job deletes it.
/// </summary>
internal readonly record struct JobFinish(DateTime UtcNow, TimeSpan Retention)
{
    public DateTime ExpiresAt => UtcNow + Retention;
}

/// <summary>Why an attempt failed, as the row keeps it, and when the failure is recorded.</summary>
/// <param name="ErrorMessage">The message the row records.</param>
/// <param name="UtcNow">When the failure is recorded.</param>
/// <param name="Retention">How long the row is kept should the failure finish the job.</param>
internal readonly record struct AttemptFailure(string ErrorMessage, DateTime UtcNow, TimeSpan Retention)
{
    public DateTime ExpiresAt => UtcNow + Retention;
}

/// <summary>
/// A failure judged against the job's attempt budget: retried while attempts remain, else dead-lettered.
/// </summary>
/// <param name="Failure">The failure the row records either way.</param>
/// <param name="MaxAttempts">The job type's attempt budget.</param>
/// <param name="NextAttemptAt">
/// When the next attempt is due, should one remain: the time its wake-up is scheduled for, which the status endpoint
/// shows.
/// </param>
/// <param name="DeferCount">
/// The attempts the job gave back by deferring, which do not count against <paramref name="MaxAttempts"/>.
/// </param>
internal readonly record struct RetryableFailure(
    AttemptFailure Failure,
    int MaxAttempts,
    DateTime NextAttemptAt,
    int DeferCount = 0);

/// <summary>A defer of an attempt: the job waits until <paramref name="NextAttemptAt"/>, with the attempt given back.</summary>
internal readonly record struct JobDeferral(DateTime NextAttemptAt);
