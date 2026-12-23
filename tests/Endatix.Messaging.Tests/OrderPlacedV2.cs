using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging.Tests;

/// <summary>
/// An event body that refuses a message the way generated contract types do: its converter throws an
/// <see cref="ArgumentException"/> for a missing or null field and a <see cref="JsonException"/> for an unknown value.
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

            ArgumentNullException.ThrowIfNull(orderId);
            return channel is "web" or "shop"
                ? new(orderId, channel)
                : throw new JsonException("The channel is not in the fixed list.");
        }

        public override void Write(Utf8JsonWriter writer, OrderPlacedV2 value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
