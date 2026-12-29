namespace Endatix.Messaging.RabbitMQ;

/// <summary>
/// What a work queue or its dead-letter queue must be so that no message is lost. The README lists the same arguments for
/// infrastructure, the tests create their queues from <see cref="Arguments"/>, and <see cref="QueueSafetyCheck"/> refuses
/// any queue that differs.
/// </summary>
/// <param name="Required">Settings, named without the <c>x-</c> of their argument, that must have exactly this value.</param>
/// <param name="Forbidden">Settings that must not be set.</param>
/// <param name="IsDeliveryLimited">
/// Whether the queue must have a delivery limit. A dead letter keeps the delivery count it arrived with, so with a limit
/// on the dead-letter queue a redrive that loses its connection could delete it.
/// </param>
internal sealed record QueueShape(
    IReadOnlyDictionary<string, string> Required,
    IReadOnlyList<string> Forbidden,
    bool IsDeliveryLimited)
{
    internal const string TYPE = "quorum";
    private const int UNLIMITED = -1;

    private static readonly Dictionary<string, string> _common = new() { ["overflow"] = "reject-publish" };

    internal static QueueShape WorkQueue(string queue) => new(
        new Dictionary<string, string>(_common)
        {
            ["dead-letter-exchange"] = "",
            ["dead-letter-routing-key"] = DeadLetterQueue.For(queue),
            ["dead-letter-strategy"] = "at-least-once"
        },
        ["expires"],
        IsDeliveryLimited: true);

    internal static QueueShape DeadLetters { get; } = new(_common, ["expires", "message-ttl"], IsDeliveryLimited: false);

    /// <summary>The arguments the queue is created with. <paramref name="deliveryLimit"/> counts only on a limited queue.</summary>
    internal Dictionary<string, object?> Arguments(int deliveryLimit)
    {
        var arguments = Required.ToDictionary(setting => $"x-{setting.Key}", setting => (object?)setting.Value);
        arguments["x-queue-type"] = TYPE;
        arguments["x-delivery-limit"] = IsDeliveryLimited ? deliveryLimit : UNLIMITED;
        return arguments;
    }
}
