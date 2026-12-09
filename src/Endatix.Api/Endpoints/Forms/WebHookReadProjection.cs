using System.Text.Json;
using Endatix.Core.Entities;

namespace Endatix.Api.Endpoints.Forms;

internal static class WebHookReadProjection
{
    private static readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web);

    internal static string? SafeSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            var config = JsonSerializer.Deserialize<WebHookConfiguration>(json, _options);
            return config?.Events is null || config.Events.Values.Any(e => e?.WebHookEndpoints is null)
                ? null : JsonSerializer.Serialize(new { Events = config.Events.ToDictionary(p => p.Key, p => Visible(p.Value)) });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object Visible(WebHookEventConfig config) => new
    {
        config.IsEnabled,
        WebHookEndpoints = config.WebHookEndpoints.Where(e => e is not null).Select(e => new { e.Url })
    };
}
