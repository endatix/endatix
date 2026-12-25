using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>
/// What a receiver needs to read one queue. The queue's topics and its delivery limit belong to whoever creates it.
/// </summary>
/// <param name="Queue">The queue's name.</param>
/// <param name="FreeSlots">
/// How many unsettled deliveries the receiver may have at a time. Zero means it does not consume at all, never "no limit".
/// </param>
/// <param name="HandlerDeadline">The longest one handler call may take. Keep it well under the broker's consumer timeout.</param>
[Experimental("ENDATIX0015")]
public sealed record Subscription(string Queue, int FreeSlots, TimeSpan HandlerDeadline)
{
    /// <summary>How many unsettled deliveries the receiver may have at a time. Never negative.</summary>
    public int FreeSlots { get; } = FreeSlots >= 0
        ? FreeSlots
        : throw new ArgumentOutOfRangeException(nameof(FreeSlots), FreeSlots, "The number of free slots cannot be negative.");

    /// <summary>The longest one handler call may take. Always positive.</summary>
    public TimeSpan HandlerDeadline { get; } = HandlerDeadline > TimeSpan.Zero
        ? HandlerDeadline
        : throw new ArgumentOutOfRangeException(nameof(HandlerDeadline), HandlerDeadline, "A handler needs a positive deadline.");
}
