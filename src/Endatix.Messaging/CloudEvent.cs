using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Endatix.Messaging;

/// <summary>
/// An event in the CloudEvents 1.0 JSON format, structured mode: the whole message body is this one JSON object.
/// Attributes not listed here are ignored, also when one is written twice; a listed attribute written twice is refused.
/// </summary>
[Experimental("ENDATIX0012")]
public sealed record CloudEvent
{
    private const string SUPPORTED_SPEC_VERSION = "1.0";

    private static readonly JsonSerializerOptions _readOptions = new()
    {
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    private static readonly JsonSerializerOptions _dataOptions = new(_readOptions)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RefuseNull } }
    };

    /// <summary>The CloudEvents version. Only 1.0 can be read.</summary>
    [JsonPropertyName("specversion")]
    [JsonRequired]
    public string SpecVersion { get; init; } = SUPPORTED_SPEC_VERSION;

    /// <summary>Identifies the event. An event delivered twice has the same id both times.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary>Where the event comes from, as a URI reference.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>The event's name, such as <c>submission.updated</c>.</summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>When the event happened: an RFC 3339 time with an offset. A leap second is read as the second before it.</summary>
    [JsonPropertyName("time")]
    [JsonConverter(typeof(Rfc3339TimeConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Time { get; init; }

    /// <summary>The media type of <see cref="Data"/>.</summary>
    [JsonPropertyName("datacontenttype")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataContentType { get; init; }

    /// <summary>
    /// The address of the schema <see cref="Data"/> follows. Its last segment names the event and the version:
    /// <c>submission.updated.v1.json</c>.
    /// </summary>
    [JsonPropertyName("dataschema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataSchema { get; init; }

    /// <summary>The tenant the event belongs to. An extension attribute.</summary>
    [JsonPropertyName("tenantid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TenantId { get; init; }

    /// <summary>The W3C trace context of the change that raised the event. An extension attribute.</summary>
    [JsonPropertyName("traceparent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TraceParent { get; init; }

    /// <summary>The event's body, as the JSON that arrived. <see cref="ReadData{T}"/> reads it into a record.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Data { get; init; }

    /// <summary>Reads a message body.</summary>
    /// <exception cref="InvalidMessageException">
    /// The body is not a CloudEvent, lacks a required attribute, or has another CloudEvents version.
    /// </exception>
    public static CloudEvent Read(ReadOnlyMemory<byte> utf8Json)
    {
        var message = Deserialize(
            () => JsonSerializer.Deserialize<CloudEvent>(utf8Json.Span, _readOptions), "The message is not a CloudEvent");

        ThrowIfEmpty(message.SpecVersion, "specversion");
        ThrowIfEmpty(message.Id, "id");
        ThrowIfEmpty(message.Source, "source");
        ThrowIfEmpty(message.Type, "type");
        return message.SpecVersion == SUPPORTED_SPEC_VERSION
            ? message
            : throw new InvalidMessageException(
                $"CloudEvents version '{message.SpecVersion}' is not supported, only {SUPPORTED_SPEC_VERSION}.");
    }

    /// <summary>
    /// Whether the message is this version of this event, so a consumer that reads two versions can pick the record.
    /// It does not look at <see cref="Data"/>.
    /// </summary>
    public bool Carries<T>() where T : class, IEventData => Type == T.EventType && SchemaFile == SchemaFileOf<T>();

    /// <summary>Reads <see cref="Data"/> as one version of one event. Fields the record does not know are ignored.</summary>
    /// <exception cref="InvalidMessageException">
    /// The message is another event or version, or its data lacks a required field.
    /// </exception>
    public T ReadData<T>() where T : class, IEventData
    {
        if (!Carries<T>())
        {
            throw new InvalidMessageException(
                $"This consumer reads '{T.EventType}' as {SchemaFileOf<T>()}, but the message is '{Type}' with the schema '{DataSchema}'.");
        }

        return Data is { } data
            ? Deserialize(() => data.Deserialize<T>(_dataOptions), $"The data does not match {SchemaFileOf<T>()}")
            : throw new InvalidMessageException($"The message '{Type}' has no data.");
    }

    private string? SchemaFile => DataSchema?[(DataSchema.LastIndexOf('/') + 1)..];

    private static string SchemaFileOf<T>() where T : class, IEventData => $"{T.EventType}.v{T.Version}.json";

    /// <summary>The event schemas allow no null: an optional field without a value is left out.</summary>
    private static void RefuseNull(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            property.IsSetNullable = false;
        }
    }

    private static T Deserialize<T>(Func<T?> read, string problem) where T : class
    {
        try
        {
            return read() ?? throw new InvalidMessageException($"{problem}: it is null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidMessageException($"{problem} at {exception.Path}: {exception.Message}", exception);
        }
    }

    private static void ThrowIfEmpty(string value, string attribute)
    {
        if (value.Length == 0)
        {
            throw new InvalidMessageException($"The message is not a CloudEvent: '{attribute}' is empty.");
        }
    }
}
