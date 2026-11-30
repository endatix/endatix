using System.Text.Json;
using Endatix.Core.Common;
using Endatix.Core.Entities;
using Endatix.Modules.Integrations.Contracts;

namespace Endatix.Modules.Integrations;

internal sealed class EndpointConfiguration(EndpointHeaders headers, OutboundAddressPolicy policy)
{
    public bool ConflictsWithLegacy(WebHookEndpoint endpoint, EndpointInput input) =>
        LegacySettingsOverlap.OwnsConfiguration(endpoint) && !LegacySettingsOverlap.AllowsEdit(endpoint, input, headers);

    public string? Apply(WebHookEndpoint endpoint, EndpointInput input)
    {
        var error = SubscriptionError(input) ?? (input.CustomHeaders is null ? null : ValidateHeaders(input.CustomHeaders));
        if (error is not null)
        {
            return error;
        }

        if (input.CustomHeaders is null && !string.Equals(endpoint.Url, input.Url, StringComparison.Ordinal)
            && headers.HasCredentials(endpoint.TenantId, endpoint.CustomHeadersCiphertext))
        {
            return "Supply replacement custom headers or an empty object when changing this destination URL.";
        }
        var encrypted = input.CustomHeaders is null ? endpoint.CustomHeadersCiphertext
            : headers.Protect(endpoint.TenantId, input.Events.Distinct().ToDictionary(e => e, _ => input.CustomHeaders));
        endpoint.SetUrl(input.Url);
        endpoint.Configure(input.Name, input.Events, encrypted);
        return null;
    }

    private string? SubscriptionError(EndpointInput input)
    {
        if (input.Events is not { Length: > 0 })
        {
            return "Choose at least one webhook event.";
        }
        foreach (var name in input.Events)
        {
            var check = WebHookSubscription.Add(name, input.Url, policy);
            if (!check.IsSuccess)
            {
                return check.ValidationErrors.First().ErrorMessage;
            }
        }
        return null;
    }

    private static string? ValidateHeaders(Dictionary<string, string> supplied)
    {
        if (EndpointHeaders.ReservedHeaderError(supplied.Keys) is { } collision)
        {
            return collision;
        }

        using var request = new HttpRequestMessage();
        foreach (var (name, value) in supplied)
        {
            if (!CanAdd(request, name, value))
            {
                return "Provide valid custom request headers.";
            }
        }
        return null;
    }

    private static bool CanAdd(HttpRequestMessage request, string name, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => c is < ' ' or > '~') || IsTransportHeader(name))
        {
            return false;
        }
        try
        {
            request.Headers.Add(name, value);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsTransportHeader(string name) =>
        name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Endatix-", StringComparison.OrdinalIgnoreCase);

    public EndpointDetails Details(WebHookEndpoint e)
    {
        var events = JsonSerializer.Deserialize<string[]>(e.EventTypesJson)!;
        var warning = events.Select(name => EndpointHeaders.ReservedHeaderError(headers.ForEvent(e.TenantId,
            e.CustomHeadersCiphertext, name).Keys)).FirstOrDefault(message => message is not null);
        return new(e.Id, e.FormId, e.Name, e.Url, events, e.IsEnabled, e.SigningSecretHint, e.Source, e.Version, warning);
    }
}
