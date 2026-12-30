namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// The queue each outbox subscriber receives its events on when the host delivers through a message broker: one queue
/// per subscriber, named by its job type. Infrastructure creates these queues; the app only publishes to them.
/// </summary>
internal sealed class OutboxSubscriberQueues(OutboxSubscriptions subscriptions)
{
    /// <summary>Every queue a subscriber on this host receives on, once each.</summary>
    public IReadOnlyList<string> All { get; } = [.. subscriptions.All.Select(NameOf).Distinct(StringComparer.Ordinal)];

    /// <summary>The queues of the subscribers to <paramref name="eventType"/>, in registration order.</summary>
    public IReadOnlyList<string> For(string eventType) => [.. subscriptions.For(eventType).Select(NameOf)];

    private static string NameOf(OutboxJobSubscription subscription) => subscription.JobType;
}
