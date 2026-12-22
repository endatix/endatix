using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>
/// The queue a receiver reads and how long its handler may take. Topics and the delivery limit belong to whoever
/// creates the queue.
/// </summary>
/// <param name="Queue">The queue's name.</param>
/// <param name="HandlerDeadline">The longest one handler call may take. Keep it well under the broker's consumer timeout.</param>
[Experimental("ENDATIX0012")]
public sealed record Subscription(string Queue, TimeSpan HandlerDeadline)
{
    /// <summary>The longest one handler call may take. Always positive.</summary>
    public TimeSpan HandlerDeadline { get; } = HandlerDeadline > TimeSpan.Zero
        ? HandlerDeadline
        : throw new ArgumentOutOfRangeException(nameof(HandlerDeadline), HandlerDeadline, "A handler needs a positive deadline.");
}
