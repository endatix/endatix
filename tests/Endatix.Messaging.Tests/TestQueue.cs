namespace Endatix.Messaging.Tests;

/// <param name="Name">The work queue's name.</param>
/// <param name="DeliveryLimit">
/// How often a message is delivered again after a failed delivery: with 2, a handler sees it with
/// <see cref="Delivery.DeliveryCount"/> 0, 1 and 2.
/// </param>
public sealed record TestQueue(string Name, int DeliveryLimit);
