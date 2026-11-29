using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Entities;

namespace Endatix.Api.Endpoints.TenantSettings;

// Only a replacement is strict. Stored settings, including those written by older clients, keep their reader.
internal sealed class WebHookReplacementConverter : JsonConverter<WebHookConfiguration>
{
    private static readonly JsonSerializerOptions _replacementOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public override bool HandleNull => true;

    public override WebHookConfiguration Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        Replacement? replacement;
        try
        {
            replacement = JsonSerializer.Deserialize<Replacement>(ref reader, _replacementOptions);
        }
        catch (JsonException)
        {
            // Parser details can contain caller-supplied member names.
            throw InvalidReplacement();
        }

        return replacement?.Events is { } events ? new WebHookConfiguration { Events = events } : throw InvalidReplacement();
    }

    public override void Write(Utf8JsonWriter writer, WebHookConfiguration value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);

    private static JsonException InvalidReplacement() => new("Provide a webhook configuration with one explicit events map.");

    private sealed record Replacement([property: JsonRequired] Dictionary<string, WebHookEventConfig> Events);
}
