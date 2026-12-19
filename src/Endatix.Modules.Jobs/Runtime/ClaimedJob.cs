using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// A job as a successful claim took it. <see cref="AttemptCount"/> is the attempt that claim consumed,
/// and every later write for the job is fenced on it. <see cref="DeferCount"/> is the attempts handlers gave back by
/// deferring the job.
/// </summary>
internal sealed record ClaimedJob(
    long Id,
    string JobType,
    long TenantId,
    string PayloadJson,
    int AttemptCount,
    string? TraceId,
    JobStatus Status,
    int DeferCount = 0)
{
    /// <summary>The attempts spent against the job type's budget, this one included.</summary>
    public int SpentAttempts => AttemptCount - DeferCount;
}
