using System.Text;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

internal sealed record RabbitMqEnvelope(string RoutingKey, BasicProperties Properties, ReadOnlyMemory<byte> Body)
{
    // Nest application headers so broker-owned death and confirmation metadata never collide with them.
    private const string APPLICATION_HEADERS = "endatix-headers";

    internal static RabbitMqEnvelope Encode(Envelope message) => new(message.Topic, new BasicProperties
    {
        MessageId = message.MessageId,
        Type = message.Topic,
        ContentType = "application/json",
        DeliveryMode = DeliveryModes.Persistent,
        Headers = new Dictionary<string, object?>
        {
            [APPLICATION_HEADERS] = message.Headers.ToDictionary(pair => pair.Key, pair => (object?)pair.Value)
        }
    }, Encoding.UTF8.GetBytes(message.Body));

    internal static Envelope Decode(IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body)
    {
        var headers = properties.Headers;
        var application = headers?.TryGetValue(APPLICATION_HEADERS, out var value) == true
            && value is IDictionary<string, object?> table
            ? table.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetString((byte[])pair.Value!))
            : [];
        var count = headers?.TryGetValue("x-delivery-count", out var prior) == true ? Convert.ToInt32(prior) : 0;
        return new(properties.MessageId!, properties.Type!, Encoding.UTF8.GetString(body.Span), application, count);
    }
}
