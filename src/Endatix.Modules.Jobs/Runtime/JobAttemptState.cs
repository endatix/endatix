using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>What the runtime reads of a job's row to tell whether it was cancelled, taken over or still waits.</summary>
internal sealed record JobAttemptState(JobStatus Status, int AttemptCount, DateTime? NextAttemptAt = null);

/// <summary>
/// The row a defer left: <c>Pending</c> at the attempt that deferred, which a defer leaves as it was, and due at the
/// time the row holds, which a slow write may have moved later than the one the handler gave.
/// </summary>
internal sealed record DeferredWait(int Attempt, DateTime Until)
{
    /// <summary>
    /// The wait <paramref name="row"/> holds for a defer of <paramref name="attempt"/>, if it still holds one. Only
    /// that attempt's defer leaves the row <c>Pending</c> at its count: any newer attempt has counted itself first.
    /// </summary>
    public static DeferredWait? LeftBy(int attempt, JobAttemptState? row) =>
        row is { Status: JobStatus.Pending, NextAttemptAt: { } dueAt } && row.AttemptCount == attempt
            ? new DeferredWait(attempt, dueAt)
            : null;

    /// <summary>Whether <paramref name="row"/> still waits on this defer, and on no newer attempt's write.</summary>
    public bool IsWaitedOnBy(JobAttemptState? row) => LeftBy(Attempt, row) is not null;
}
