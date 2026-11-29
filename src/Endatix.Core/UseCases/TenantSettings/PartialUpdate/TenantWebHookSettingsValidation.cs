using System.Text.Json;
using Endatix.Core.Common;
using Endatix.Core.Entities;

namespace Endatix.Core.UseCases.TenantSettings.PartialUpdate;

internal static class TenantWebHookSettingsValidation
{
    internal static string? Error(JsonElement snapshot, OutboundAddressPolicy policy)
    {
        var settings = snapshot.Deserialize<WebHookConfiguration>();
        if (settings?.Events is null || settings.Events.Values.Any(config => config?.WebHookEndpoints is null))
        {
            return "Provide an events map and an endpoint list for each event.";
        }

        var endpoints = settings.Events.Values.SelectMany(config => config.WebHookEndpoints).ToArray();
        if (endpoints.Any(endpoint => string.IsNullOrWhiteSpace(endpoint?.Url)))
        {
            return "Each webhook destination needs a URL.";
        }

        return WebHookConfiguration.RetiredKeyError(settings)
            ?? AuthenticationError(endpoints)
            ?? WebHookConfiguration.EndpointUrlError(snapshot, policy);
    }

    private static string? AuthenticationError(WebHookEndpointConfig[] endpoints)
    {
        foreach (var authentication in endpoints.Select(endpoint => endpoint.Authentication))
        {
            if (authentication is null or { Type: "None" })
            {
                continue;
            }

            if (authentication is not { Type: "ApiKey", ApiKey: { } secret, ApiKeyHeader: { } header }
                || string.IsNullOrWhiteSpace(secret) || secret.Any(char.IsControl) || !ValidHeader(header))
            {
                return "Use None or provide a valid API key and authentication header.";
            }
        }

        return null;
    }

    private static bool ValidHeader(string header) =>
        header.Length > 0 && header.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c))
        && !header.Equals("Host", StringComparison.OrdinalIgnoreCase)
        && !header.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
        && !header.StartsWith("X-Endatix-", StringComparison.OrdinalIgnoreCase);
}
