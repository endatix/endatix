using System.Collections.Frozen;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging;

/// <summary>Reads and writes one fixed value of an event schema. Reading refuses anything but the exact value.</summary>
/// <remarks>
/// The serializer's own enum converter also accepts numbers, and reads the string <c>"answers,metadata"</c> as a single,
/// wrong value.
/// </remarks>
internal sealed class FixedValueConverter<T> : JsonConverter<T> where T : struct, Enum
{
    private static readonly FrozenDictionary<string, T> _values = typeof(T)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .ToFrozenDictionary(
            field => field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()!.Name,
            field => (T)field.GetValue(null)!);

    private static readonly FrozenDictionary<T, string> _names = _values.ToFrozenDictionary(pair => pair.Value, pair => pair.Key);

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => ReadValue(ref reader);

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => WriteValue(writer, value);

    internal static T ReadValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("The value is not a string.");
        }

        var name = reader.GetString()!;
        return _values.TryGetValue(name, out var value)
            ? value
            : throw new JsonException($"The value '{name}' is not one of {string.Join(", ", _values.Keys)}.");
    }

    internal static void WriteValue(Utf8JsonWriter writer, T value) =>
        writer.WriteStringValue(_names.TryGetValue(value, out var name)
            ? name
            : throw new JsonException($"'{value}' is not a value of {typeof(T).Name}."));
}
