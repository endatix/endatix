using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging.Tests;

/// <summary>
/// An event body that refuses a message the way generated contract types do: its converter throws an
/// <see cref="ArgumentException"/> for a wrong field and a <see cref="JsonException"/> for an unknown value. Both
/// messages quote the value, which must not reach a log.
/// </summary>
internal sealed record OrderPlacedV2(string OrderId, string Channel)
{
    public static JsonSerializerOptions Options { get; } = new() { Converters = { new Converter() } };

    private sealed class Converter : JsonConverter<OrderPlacedV2>
    {
        public override OrderPlacedV2 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string? orderId = null;
            string? channel = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case "orderId":
                        orderId = reader.GetString();
                        break;
                    case "channel":
                        channel = reader.GetString();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return Checked(orderId, channel);
        }

        private static OrderPlacedV2 Checked(string? orderId, string? channel)
        {
            ArgumentNullException.ThrowIfNull(orderId);
            if (!orderId.All(char.IsAsciiDigit))
            {
                throw new ArgumentException($"'{orderId}' is not a number.", nameof(orderId));
            }
            return channel is "web" or "shop"
                ? new(orderId, channel)
                : throw new JsonException($"The channel '{channel}' is not in the fixed list.");
        }

        public override void Write(Utf8JsonWriter writer, OrderPlacedV2 value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
