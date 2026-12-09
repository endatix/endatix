using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Common;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Entities;

/// <summary>A validated change to one event membership on an existing owner.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookSubscription
{
    private readonly string _settingsKey;
    private readonly string? _url;
    /// <summary>The opaque identity of the exact destination URL.</summary>
    public string DestinationKey { get; }

    private WebHookSubscription(string settingsKey, string key, string? url)
    {
        _settingsKey = settingsKey;
        DestinationKey = key;
        _url = url;
    }

    /// <summary>Validates the event and URL before constructing an addition.</summary>
    public static Result<WebHookSubscription> Add(string eventName, string url, OutboundAddressPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return Result.Invalid(new ValidationError("Provide a destination URL."));
        }
        var endpoint = JsonSerializer.SerializeToElement(new WebHookEndpointConfig { Url = url });
        return WebHookConfiguration.EndpointUrlError(endpoint, policy) is { } error
            ? Result.Invalid(new ValidationError(error)) : Create(eventName, WebHookDestinations.Key(url), url);
    }

    /// <summary>Selects one event membership to remove without transmitting a URL.</summary>
    public static Result<WebHookSubscription> Remove(string eventName, string key) =>
        key is { Length: 64 } && key.All(char.IsAsciiHexDigitLower)
            ? Create(eventName, key, null) : Result.Invalid(new ValidationError("Provide a configured destination key."));

    private static Result<WebHookSubscription> Create(string eventName, string key, string? url)
    {
        var name = WebHookOperation.BySettingsKey.FirstOrDefault(pair => pair.Value.EventName == eventName).Key;
        return name is null ? Result.Invalid(new ValidationError("Unknown webhook event."))
            : new WebHookSubscription(name, key, url);
    }

    /// <summary>Changes the owner's stored configuration and signing state together. False means the membership already matched.</summary>
    public Result<bool> Apply(IWebHookOwner owner)
    {
        var settings = ReadSettings(owner);
        if (!settings.IsSuccess)
        {
            return settings.ToErrorResult<bool>();
        }
        return owner switch
        {
            Form form => Apply(settings.Value, form.UpdateWebHookSettings),
            TenantSettings tenant => Apply(settings.Value, tenant.UpdateWebHookSettings),
            _ => Result.Invalid(new ValidationError("Unsupported subscription owner."))
        };
    }

    private static readonly JsonSerializerOptions _storedOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Reads a detached snapshot with unambiguous event keys for subscription inspection and changes.</summary>
    public static Result<WebHookConfiguration> ReadSettings(IWebHookOwner owner) => owner switch
    {
        Form form => ReadStoredSettings(form.WebHookSettingsJson),
        TenantSettings tenant => ReadStoredSettings(tenant.WebHookSettingsJson),
        _ => Result.Invalid(new ValidationError("Unsupported subscription owner."))
    };

    private static Result<WebHookConfiguration> ReadStoredSettings(string? storedJson)
    {
        // Do not normalize a legacy or extended document if the writer cannot round-trip its fields.
        WebHookConfiguration? config;
        try
        {
            config = storedJson is null ? new() : JsonSerializer.Deserialize<WebHookConfiguration>(storedJson, _storedOptions);
        }
        catch (JsonException)
        {
            return Result.Conflict("Stored webhook settings could not be read without losing fields.");
        }
        if (config?.Events is null || config.Events.Values.Any(Incomplete))
        {
            return Result.Conflict("Stored webhook settings are incomplete.");
        }
        return config.Events.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == config.Events.Count
            ? config : Result.Conflict("Stored webhook settings name the same event more than once.");
    }

    private static bool Incomplete(WebHookEventConfig? entry) =>
        entry?.WebHookEndpoints is null || entry.WebHookEndpoints.Any(endpoint => string.IsNullOrWhiteSpace(endpoint?.Url));

    private Result<bool> Apply(WebHookConfiguration config, Action<WebHookConfiguration> persist)
    {
        if (WebHookConfiguration.RetiredKeyError(config) is { } error)
        {
            return Result.Invalid(new ValidationError(error));
        }
        var stored = config.Events.Keys.FirstOrDefault(key => string.Equals(key, _settingsKey, StringComparison.OrdinalIgnoreCase));
        var subscription = stored is null ? new WebHookEventConfig { IsEnabled = true } : config.Events[stored];
        if (!Change(subscription.WebHookEndpoints))
        {
            return false;
        }
        config.Events[stored ?? _settingsKey] = subscription;
        persist(config);
        return true;
    }

    /// <summary>Apply this single membership edit to a detached projection inside an owner transaction.</summary>
    public Result<bool> EditProjection(WebHookConfiguration config) => Apply(config, _ => { });

    private bool Change(List<WebHookEndpointConfig> endpoints)
    {
        bool Matches(WebHookEndpointConfig e) => !string.IsNullOrEmpty(e?.Url) && WebHookDestinations.Key(e.Url) == DestinationKey;
        if (_url is null)
        {
            return endpoints.RemoveAll(Matches) != 0;
        }
        if (endpoints.Exists(Matches))
        {
            return false;
        }
        endpoints.Add(new() { Url = _url });
        return true;
    }
}
