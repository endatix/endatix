using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging;

/// <summary>
/// An event in the CloudEvents 1.0 JSON format, structured mode: the whole message body is this one JSON object.
/// Attributes not listed here are ignored, also when one is written twice; a listed attribute written twice is refused.
/// </summary>
[Experimental("ENDATIX0012")]
public sealed record CloudEvent
{
    private const string SUPPORTED_SPEC_VERSION = "1.0";
    private const string SCHEMA_EXTENSION = ".yaml";

    private static readonly JsonSerializerOptions _readOptions = new()
    {
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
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

    /// <summary>The address of the schema <see cref="Data"/> follows.</summary>
    [JsonPropertyName("dataschema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataSchema { get; init; }

    /// <summary>
    /// The version of the event, from the file name that ends <see cref="DataSchema"/>:
    /// <c>submission.updated.v1.yaml</c> is version 1 of <c>submission.updated</c>. <see langword="null"/> when that is
    /// not a schema file of this <see cref="Type"/>.
    /// </summary>
    [JsonIgnore]
    public int? DataVersion => DataSchema is { } schema ? VersionIn(schema[(schema.LastIndexOf('/') + 1)..], Type) : null;

    /// <summary>The tenant the event belongs to. An extension attribute.</summary>
    [JsonPropertyName("tenantid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TenantId { get; init; }

    /// <summary>The W3C trace context of the change that raised the event. An extension attribute.</summary>
    [JsonPropertyName("traceparent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TraceParent { get; init; }

    /// <summary>The event's body, as the JSON that arrived. <see cref="ReadData{T}"/> reads it.</summary>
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

    /// <summary>Reads <see cref="Data"/> as <typeparamref name="T"/>. The caller checks the event and its version first.</summary>
    /// <param name="options">The JSON settings that belong to <typeparamref name="T"/>.</param>
    /// <exception cref="InvalidMessageException">
    /// There is no data, or reading it threw a <see cref="JsonException"/> or an <see cref="ArgumentException"/>.
    /// </exception>
    public T ReadData<T>(JsonSerializerOptions options) where T : class
    {
        ArgumentNullException.ThrowIfNull(options);
        return Data is { } data
            ? Deserialize(() => data.Deserialize<T>(options), $"The data of '{Type}' is not a valid {typeof(T).Name}")
            : throw new InvalidMessageException($"The message '{Type}' has no data.");
    }

    private static int? VersionIn(string schemaFile, string eventType)
    {
        var start = $"{eventType}.v";
        return schemaFile.StartsWith(start, StringComparison.Ordinal)
            && schemaFile.EndsWith(SCHEMA_EXTENSION, StringComparison.Ordinal)
            && int.TryParse(schemaFile[start.Length..^SCHEMA_EXTENSION.Length], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
                ? version
                : null;
    }

    private static T Deserialize<T>(Func<T?> read, string problem) where T : class
    {
        try
        {
            return read() ?? throw new InvalidMessageException($"{problem}: it is null.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new InvalidMessageException($"{problem}: {exception.Message}", exception);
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
