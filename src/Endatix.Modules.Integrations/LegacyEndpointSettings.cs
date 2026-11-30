using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.WebHooks;

namespace Endatix.Modules.Integrations;

internal sealed class LegacyEndpointSettings(string url)
{
    private readonly SortedSet<string> _enabledEvents = new(StringComparer.Ordinal);
    public string Url { get; } = url;
    public bool IsEnabled => _enabledEvents.Count != 0;
    public IEnumerable<string> Events => IsEnabled ? _enabledEvents : Headers.Keys.Order(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, string>> Headers { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> ExplicitAuthentication { get; } = new(StringComparer.Ordinal);

    public static IEnumerable<LegacyEndpointSettings> Read(WebHookConfiguration settings)
    {
        var byUrl = new Dictionary<string, LegacyEndpointSettings>(StringComparer.Ordinal);
        foreach (var (key, operation) in WebHookOperation.BySettingsKey)
        {
            if (LegacyWebHookSettingsKeys.TryGetEventConfig(settings, key, out var config) && config is not null)
            {
                AddDestinations(byUrl, operation.EventName, config);
            }
        }
        return byUrl.Values;
    }

    private static void AddDestinations(Dictionary<string, LegacyEndpointSettings> byUrl, string eventName, WebHookEventConfig config)
    {
        foreach (var endpoint in config.WebHookEndpoints.Where(e => !string.IsNullOrWhiteSpace(e?.Url)).DistinctBy(e => e.Url, StringComparer.Ordinal))
        {
            if (!byUrl.TryGetValue(endpoint.Url, out var settings))
            {
                byUrl[endpoint.Url] = settings = new(endpoint.Url);
            }
            settings.AddEvent(eventName, endpoint.Authentication, config.IsEnabled);
        }
    }

    private void AddEvent(string eventName, WebHookAuthConfig? auth, bool enabled)
    {
        if (auth is not null)
        {
            ExplicitAuthentication.Add(eventName);
        }
        Headers[eventName] = auth is { Type: "ApiKey", ApiKeyHeader: { } header, ApiKey: { } value }
            ? new() { [header] = value } : [];
        if (enabled)
        {
            _enabledEvents.Add(eventName);
        }
    }
}
