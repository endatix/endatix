using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>What the runtime reads of a job's row to tell whether it was cancelled, taken over or still waits.</summary>
internal sealed record JobAttemptState(JobStatus Status, int AttemptCount, DateTime? NextAttemptAt = null);

/// <summary>
/// The row a defer left: <c>Pending</c> at the attempt that deferred, which a defer leaves as it was, and due at the
/// defer's time.
/// </summary>
internal sealed record DeferredWait(int Attempt, DateTime Until)
{
    // PostgreSQL keeps a time to the microsecond, so the time read back can be short of the one written by less.
    private static readonly TimeSpan _storedPrecision = TimeSpan.FromMicroseconds(1);

    /// <summary>Whether <paramref name="row"/> still waits on this defer, and on no newer attempt's write.</summary>
    public bool IsWaitedOnBy(JobAttemptState? row) =>
        row is { Status: JobStatus.Pending, NextAttemptAt: { } dueAt }
        && row.AttemptCount == Attempt
        && (dueAt - Until).Duration() < _storedPrecision;
}
