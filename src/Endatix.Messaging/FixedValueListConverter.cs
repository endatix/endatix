using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging;

/// <summary>
/// Reads and writes a list of fixed values, such as <c>["answers", "metadata"]</c>. Reading refuses an empty list, a
/// repeated value and an unknown value, as the event schemas do with <c>minItems</c>, <c>uniqueItems</c> and
/// <c>enum</c>. Writing does not check for an empty list or a repeated value, so it cannot block the change it reports.
/// </summary>
internal sealed class FixedValueListConverter<T> : JsonConverter<IReadOnlyCollection<T>> where T : struct, Enum
{
    public override IReadOnlyCollection<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("The value is not a list.");
        }

        var values = new List<T>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var value = FixedValueConverter<T>.ReadValue(ref reader);
            if (values.Contains(value))
            {
                throw new JsonException($"The list holds '{reader.GetString()}' twice.");
            }
            values.Add(value);
        }
        return values.Count > 0 ? values.AsReadOnly() : throw new JsonException("The list is empty.");
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyCollection<T> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            FixedValueConverter<T>.WriteValue(writer, item);
        }
        writer.WriteEndArray();
    }
}
