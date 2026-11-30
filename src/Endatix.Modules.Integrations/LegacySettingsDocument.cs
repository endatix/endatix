using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;

namespace Endatix.Modules.Integrations;

internal static class LegacySettingsDocument
{
    private static readonly JsonSerializerOptions _options = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static bool TryRead(string? document, [NotNullWhen(true)] out WebHookConfiguration? settings)
    {
        try
        {
            settings = string.IsNullOrEmpty(document) ? new() : JsonSerializer.Deserialize<WebHookConfiguration>(document, _options);
        }
        catch (JsonException)
        {
            settings = null;
        }
        return settings?.Events is { } events && events.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == events.Count
            && events.All(e => KnownKey(e.Key) && e.Value?.WebHookEndpoints?.All(IsComplete) == true);
    }

    private static bool KnownKey(string key) => WebHookOperation.BySettingsKey.ContainsKey(key)
        || WebHookConfiguration.RetiredEventKeys.Keys.Contains(key, StringComparer.OrdinalIgnoreCase);

    private static bool IsComplete(WebHookEndpointConfig? entry) => entry is not null && !string.IsNullOrWhiteSpace(entry.Url)
        && entry.Authentication switch
        {
            null or { Type: "None" } => true,
            { Type: "ApiKey", ApiKey: { Length: > 0 }, ApiKeyHeader: { Length: > 0 } } => true,
            _ => false
        };
}
