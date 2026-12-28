using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Endatix.Messaging;

/// <summary>
/// An event in the CloudEvents 1.0 JSON format, structured mode: the whole message body is this one JSON object.
/// Attributes not listed here are ignored, also when one is written twice; a listed attribute written twice is refused.
/// </summary>
[Experimental("ENDATIX0015")]
public sealed partial record CloudEvent
{
    private const string SUPPORTED_SPEC_VERSION = "1.0";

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
    public int? DataVersion => SchemaFile().Match(DataSchema ?? "") is { Success: true } file && file.Groups["event"].Value == Type
        ? int.Parse(file.Groups["version"].ValueSpan, CultureInfo.InvariantCulture)
        : null;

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
        var message = Deserialize(utf8Json.Span);
        ThrowIfEmpty(message.SpecVersion, "specversion");
        ThrowIfEmpty(message.Id, "id");
        ThrowIfEmpty(message.Source, "source");
        ThrowIfEmpty(message.Type, "type");
        return message.SpecVersion == SUPPORTED_SPEC_VERSION
            ? message
            : throw new InvalidMessageException(
                $"CloudEvents version '{message.SpecVersion}' is not supported, only {SUPPORTED_SPEC_VERSION}.");
    }

    /// <summary>Reads <see cref="Data"/> as <typeparamref name="T"/>, the body of one version of one event.</summary>
    /// <param name="type">The event that <typeparamref name="T"/> describes, such as <c>submission.updated</c>.</param>
    /// <param name="version">The version of that event that <typeparamref name="T"/> describes.</param>
    /// <param name="options">
    /// The JSON settings that come with <typeparamref name="T"/>: for a type from <c>Endatix.Contracts</c>, that
    /// package's <c>EventJson.Options</c>. With other settings a valid body can be refused, and then valid messages go to
    /// the dead letters.
    /// </param>
    /// <exception cref="InvalidMessageException">
    /// The message is another event or version, there is no data, or reading it threw a <see cref="JsonException"/> or an
    /// <see cref="ArgumentException"/>. The reason holds nothing from the data; the inner exception can.
    /// </exception>
    public T ReadData<T>(string type, int version, JsonSerializerOptions options) where T : class
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfNot(type, version);

        try
        {
            return Data?.Deserialize<T>(options) ?? throw new InvalidMessageException($"The message '{Type}' has no data.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            var problem = exception is ArgumentException { ParamName: { } field }
                ? $"'{field}' is missing or not allowed."
                : "it holds a value the type does not accept.";
            throw new InvalidMessageException($"The data of '{Type}' is not a valid {typeof(T).Name}: {problem}", exception);
        }
    }

    /// <summary>Leaves <see cref="Data"/> out, so logging a message does not log the event's body.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture,
            $"SpecVersion = {SpecVersion}, Id = {Id}, Source = {Source}, Type = {Type}, Time = {Time:O}, ");
        builder.Append(CultureInfo.InvariantCulture,
            $"DataContentType = {DataContentType}, DataSchema = {DataSchema}, TenantId = {TenantId}, TraceParent = {TraceParent}");
        return true;
    }

    private void ThrowIfNot(string type, int version)
    {
        if (Type != type || DataVersion != version)
        {
            var actual = DataVersion?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            throw new InvalidMessageException(
                $"This consumer reads '{type}' version {version}, but the message is '{Type}' version {actual} with the schema '{DataSchema}'.");
        }
    }

    private static CloudEvent Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        const string PROBLEM = "The message is not a CloudEvent";
        try
        {
            return JsonSerializer.Deserialize<CloudEvent>(utf8Json, _readOptions)
                ?? throw new InvalidMessageException($"{PROBLEM}: it is null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidMessageException($"{PROBLEM}: {ProblemWithoutTheBody(exception)}", exception);
        }
    }

    /// <summary>The serializer quotes broken JSON, and a property written twice inside the data, in its own message.</summary>
    private static string ProblemWithoutTheBody(JsonException exception) =>
        exception.InnerException is JsonException || exception.Path == "$.data"
            ? $"broken JSON or a property written twice at line {exception.LineNumber}, byte {exception.BytePositionInLine}."
            : exception.Message;

    [GeneratedRegex(@"\A([^?#]*/)?(?<event>[^/?#]+)\.v(?<version>[1-9][0-9]{0,8})\.yaml([?#]|\z)", RegexOptions.ExplicitCapture)]
    private static partial Regex SchemaFile();

    private static void ThrowIfEmpty(string value, string attribute)
    {
        if (value.Length == 0)
        {
            throw new InvalidMessageException($"The message is not a CloudEvent: '{attribute}' is empty.");
        }
    }
}
