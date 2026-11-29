using System.Text.Json;
using Endatix.Core.Common;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;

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
            ?? EventNameError(settings)
            ?? AuthenticationError(endpoints)
            ?? WebHookConfiguration.EndpointUrlError(snapshot, policy);
    }

    private static string? EventNameError(WebHookConfiguration settings)
    {
        var keys = settings.Events.Keys;
        if (keys.Any(key => !WebHookOperation.BySettingsKey.ContainsKey(key)))
        {
            return "A webhook subscription names an unknown event.";
        }

        return keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == keys.Count
            ? null : "Name each webhook event only once.";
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
                || !IsPrintableAsciiKey(secret) || !ValidHeader(header, secret))
            {
                return "Use None or provide a valid API key and authentication header.";
            }
        }

        return null;
    }

    // Headers.Add parses the value; the default HTTP transport encodes it as ASCII.
    private static bool IsPrintableAsciiKey(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.All(c => c is >= ' ' and <= '~');

    private static bool ValidHeader(string header, string secret)
    {
        if (string.IsNullOrWhiteSpace(header) || IsReservedHeader(header))
        {
            return false;
        }

        // Use the sender's request-header parser, including its restrictions on known names and values.
        using var request = new HttpRequestMessage();
        try
        {
            request.Headers.Add(header, secret);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsReservedHeader(string name) =>
        name.Equals("Host", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Endatix-", StringComparison.OrdinalIgnoreCase);
}
