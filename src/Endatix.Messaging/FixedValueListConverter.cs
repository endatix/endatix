using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging;

/// <summary>
/// Reads and writes a list of fixed values, such as <c>["answers", "metadata"]</c>. Reading refuses an empty list, a
/// repeated value and an unknown value, as the event schemas do with <c>minItems</c>, <c>uniqueItems</c> and
/// <c>enum</c>. Writing does not check for an empty list or a repeated value, so it cannot block the change it reports.
/// </summary>
/// <remarks>
/// The serializer's own enum converter reads the one string <c>"answers,metadata"</c> as a single, wrong value.
/// </remarks>
internal sealed class FixedValueListConverter<T> : JsonConverter<IReadOnlyCollection<T>> where T : struct, Enum
{
    private static readonly FrozenDictionary<string, T> _values = typeof(T)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .ToFrozenDictionary(
            field => field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()!.Name,
            field => (T)field.GetValue(null)!);

    private static readonly FrozenDictionary<T, string> _names = _values.ToFrozenDictionary(pair => pair.Value, pair => pair.Key);

    public override IReadOnlyCollection<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("The value is not a list.");
        }

        var values = new List<T>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            values.Add(ReadValue(ref reader, values));
        }
        return values.Count > 0 ? values.AsReadOnly() : throw new JsonException("The list is empty.");
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyCollection<T> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            writer.WriteStringValue(_names.TryGetValue(item, out var name)
                ? name
                : throw new JsonException($"'{item}' is not a value of {typeof(T).Name}."));
        }
        writer.WriteEndArray();
    }

    private static T ReadValue(ref Utf8JsonReader reader, List<T> earlier)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("The list holds a value that is not a string.");
        }

        var name = reader.GetString()!;
        if (!_values.TryGetValue(name, out var value))
        {
            throw new JsonException($"The list holds '{name}', which is not one of {string.Join(", ", _values.Keys)}.");
        }
        return earlier.Contains(value) ? throw new JsonException($"The list holds '{name}' twice.") : value;
    }
}
