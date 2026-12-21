using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// One attempt of one job: what a fenced write matches the row on, so a caller that lost the job changes nothing.
/// </summary>
internal readonly record struct AttemptRef(ReclaimableJob Job, int AttemptCount)
{
    public long JobId => Job.JobId;
}

/// <summary>
/// An unfinished job row as a firing that holds no claim on it last read it: what that firing's write is fenced on, so
/// a row that changed since is left as it is.
/// </summary>
internal readonly record struct UnfinishedRow(ReclaimableJob Job, JobStatus Status, int AttemptCount)
{
    /// <summary>
    /// Whether the attempt at <see cref="AttemptCount"/> deferred: a defer gives its attempt back, so one dead-lettered
    /// before its own write landed is counted as the defer it was.
    /// </summary>
    public bool Deferred { get; init; }
}

/// <summary>A claim of a job row for a new attempt.</summary>
/// <param name="Job">The row and admitted type this firing expects.</param>
/// <param name="UtcNow">When the claim is made.</param>
/// <param name="MaxAttempts">The job type's attempt budget, which a recovery never claims past.</param>
/// <param name="Recovering">
/// Whether a row still <c>Processing</c> under the attempt it was read at is claimed again, as a recovery does.
/// </param>
internal sealed record JobClaim(
    ReclaimableJob Job,
    DateTime UtcNow,
    int MaxAttempts,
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
    int DeferCount);
