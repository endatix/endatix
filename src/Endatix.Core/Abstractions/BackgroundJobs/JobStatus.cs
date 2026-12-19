using System.Text.Json.Serialization;

namespace Endatix.Core.Abstractions.BackgroundJobs;

/// <summary>
/// Lifecycle state of a background job. The job row is the single source of truth for this value —
/// nothing about a job's state lives in a second system.
/// </summary>
/// <remarks>
/// Transitions: <see cref="Pending"/> → <see cref="Processing"/> → <see cref="Completed"/> |
/// <see cref="Failed"/> | <see cref="DeadLettered"/> | <see cref="Retrying"/> |
/// <see cref="Canceled"/> | <see cref="Pending"/> (the handler deferred the job), and <see cref="Retrying"/> →
/// <see cref="Processing"/>. <see cref="Canceled"/> is also reachable
/// directly from <see cref="Pending"/> or <see cref="Retrying"/> — a job cancelled while it waits does not run
/// again, and one cancelled before its first claim never runs at all.
/// <para>
/// <see cref="Pending"/> and <see cref="Retrying"/> both mean the job is waiting for its trigger to fire;
/// the scheduler, not the row, decides when that is.
/// </para>
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JobStatus
{
    /// <summary>
    /// Waiting for its first attempt, or deferred by its handler: then it has started before, and keeps any error an
    /// earlier attempt left.
    /// </summary>
    Pending = 0,

    /// <summary>Claimed by the attempt that is running it.</summary>
    Processing = 1,

    /// <summary>An attempt failed retryably; waits for its retry trigger, whose fire time NextAttemptAt reports.</summary>
    Retrying = 2,

    /// <summary>Terminal. The handler reported success.</summary>
    Completed = 3,

    /// <summary>
    /// Terminal. A <b>deterministic</b> failure — retrying cannot help. Distinct from
    /// <see cref="DeadLettered"/> because a single status cannot express "do not retry this"
    /// versus "retried and gave up", and both sweeper queries and ops dashboards need to tell
    /// them apart.
    /// </summary>
    Failed = 4,

    /// <summary>Terminal. A retryable failure that exhausted its attempt budget.</summary>
    DeadLettered = 5,

    /// <summary>Terminal. Canceled by a user or by host shutdown.</summary>
    Canceled = 6,
}
