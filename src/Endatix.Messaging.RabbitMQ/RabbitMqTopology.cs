using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

internal static class RabbitMqTopology
{
    internal const string EVENTS = "endatix.messages";
    private const string DEAD_LETTERS = "endatix.dead-letters";
    internal static string DeadLetterQueue(string queue) => $"{queue}.dlq";

    internal static async Task DeclareAsync(IChannel channel, IReadOnlyList<Subscription> topology, CancellationToken token)
    {
        await channel.ExchangeDeclareAsync(EVENTS, ExchangeType.Topic, durable: true, cancellationToken: token);
        await channel.ExchangeDeclareAsync(DEAD_LETTERS, ExchangeType.Direct, durable: true, cancellationToken: token);
        foreach (var subscription in topology)
        {
            await DeclareSubscriberAsync(channel, subscription, token);
        }
    }

    private static async Task DeclareSubscriberAsync(IChannel channel, Subscription subscription, CancellationToken token)
    {
        var queue = subscription.Queue;
        var dlq = DeadLetterQueue(queue);
        await channel.QueueDeclareAsync(dlq, true, false, false, new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: token);
        await channel.QueueBindAsync(dlq, DEAD_LETTERS, queue, cancellationToken: token);
        await channel.QueueDeclareAsync(queue, true, false, false, QueueArguments(subscription), cancellationToken: token);
        foreach (var topic in subscription.Topics)
        {
            await channel.QueueBindAsync(queue, EVENTS, topic, cancellationToken: token);
        }
    }

    private static Dictionary<string, object?> QueueArguments(Subscription subscription) => new()
    {
        ["x-queue-type"] = "quorum",
        ["x-delivery-limit"] = subscription.DeliveryLimit,
        ["x-overflow"] = "reject-publish",
        ["x-dead-letter-exchange"] = DEAD_LETTERS,
        ["x-dead-letter-routing-key"] = subscription.Queue,
        ["x-dead-letter-strategy"] = "at-least-once"
    };
}
