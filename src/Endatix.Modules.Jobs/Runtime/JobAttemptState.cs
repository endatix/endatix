using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>What a running attempt needs to know about its row: whether it was cancelled or taken over.</summary>
internal sealed record JobAttemptState(JobStatus Status, int AttemptCount);

/// <summary>The row a defer left: <c>Pending</c> at the attempt that deferred, which a defer leaves as it was.</summary>
internal sealed record DeferredWait(int Attempt, DateTime Until)
{
    /// <summary>Whether <paramref name="row"/> still waits on this defer, and on no newer attempt's write.</summary>
    public bool IsWaitedOnBy(JobAttemptState? row) => row is { Status: JobStatus.Pending } && row.AttemptCount == Attempt;
}
