using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>What the owner of a queue decides about it.</summary>
/// <param name="Name">The work queue's name.</param>
/// <param name="DeliveryLimit">
/// How often a message is delivered again after a failed delivery before it goes to the dead letters: with 2, a handler
/// sees it with <see cref="Delivery.DeliveryCount"/> 0, 1 and 2.
/// </param>
[Experimental("ENDATIX0015")]
public sealed record QueueDefinition(string Name, int DeliveryLimit)
{
    /// <summary>The work queue's name. Never blank, and without spaces at its ends.</summary>
    public string Name { get; } = !string.IsNullOrWhiteSpace(Name) && Name.Trim() == Name
        ? Name
        : throw new ArgumentException("A queue needs a name without spaces at its ends.", nameof(Name));

    /// <summary>How often a message is delivered again after a failed delivery. Never negative.</summary>
    public int DeliveryLimit { get; } = DeliveryLimit >= 0
        ? DeliveryLimit
        : throw new ArgumentOutOfRangeException(nameof(DeliveryLimit), DeliveryLimit, "The delivery limit cannot be negative.");
}
