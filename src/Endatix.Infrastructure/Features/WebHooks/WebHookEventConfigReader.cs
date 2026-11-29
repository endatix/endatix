using Ardalis.GuardClauses;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Utils;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Reads the webhook configuration of one event. The form's own configuration wins; a form without one falls
/// back to its tenant's.
/// </summary>
/// <remarks>
/// The one place that lookup lives, so inline delivery, the fan-out to webhook jobs and each job at send time all
/// resolve an event's endpoints the same way.
/// </remarks>
public sealed class WebHookEventConfigReader(
    IRepository<Form> formRepository,
    IRepository<TenantSettings> tenantSettingsRepository,
    ILogger<WebHookEventConfigReader> logger)
{
    /// <summary>
    /// The configuration of the event <paramref name="lookup"/> names, or <see langword="null"/> when neither the
    /// form nor the tenant configures it. Throws for a lookup without a tenant: that is a bug upstream, and a quiet
    /// "not configured" would drop the webhook with nothing pointing at the cause.
    /// </summary>
    public async Task<WebHookEventConfig?> GetEventConfigAsync(
        WebHookEventLookup lookup,
        CancellationToken cancellationToken) =>
        (await ResolveAsync(lookup, cancellationToken)).Event;

    internal async Task<ResolvedWebHookEvent> ResolveAsync(WebHookEventLookup lookup, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(lookup.TenantId);
        var form = lookup.FormId is { } id
            ? await formRepository.FirstOrDefaultAsync(new FormSpecifications.ByIdForTenant(id, lookup.TenantId), cancellationToken)
            : null;
        var hasFormSettings = !string.IsNullOrEmpty(form?.WebHookSettingsJson);
        var tenant = hasFormSettings ? null : await tenantSettingsRepository.FirstOrDefaultAsync(
            new TenantSettingsByTenantIdSpec(lookup.TenantId), cancellationToken);
        var config = hasFormSettings ? form!.WebHookSettings : tenant?.WebHookSettings;
        var scope = hasFormSettings ? "form" : "tenant";
        return new(scope, FindEvent(config, lookup), lookup.FormId.HasValue && form is null,
            lookup, hasFormSettings ? form : tenant, hasFormSettings ? null : form);
    }

    private WebHookEventConfig? FindEvent(WebHookConfiguration? config, WebHookEventLookup lookup)
    {
        // Event names are snake case on the wire and Pascal case as configuration keys, e.g.
        // "form_created" -> "FormCreated".
        if (config is not null
            && LegacyWebHookSettingsKeys.TryGetEventConfig(config, StringUtils.ToPascalCase(lookup.EventName), out var eventConfig))
        {
            return eventConfig;
        }

        LogNotConfigured(lookup);
        return null;
    }

    private void LogNotConfigured(WebHookEventLookup lookup) =>
        logger.LogTrace(
            "No webhook configuration found for event {EventName}, tenant {TenantId}, form {FormId}",
            lookup.EventName,
            lookup.TenantId,
            lookup.FormId);

}

/// <summary>Which event's webhook configuration to read, and for which tenant and form.</summary>
/// <param name="TenantId">The tenant whose configuration applies when the form has none.</param>
/// <param name="EventName">The event, in snake case, e.g. <c>submission_completed</c>.</param>
/// <param name="FormId">The form whose own configuration wins, if the event concerns one.</param>
public sealed record WebHookEventLookup(long TenantId, string EventName, long? FormId);

internal sealed record ResolvedWebHookEvent(string Scope, WebHookEventConfig? Event, bool MissingForm,
    WebHookEventLookup Lookup, IWebHookOwner? Owner, Form? InheritingForm)
{
    internal WebHookSigningEntry Entry(string key) =>
        Owner?.WebHookSigning.Require(key, Owner.WebHookVersion) ?? throw new InvalidDataException("Webhook owner is missing.");

    internal WebHookDestination Bind(string key) => new(Lookup, Scope == "form" ? Lookup.FormId : null, key, Entry(key).Generation);

    // A legacy tenant fallback is ambiguous if the original form is gone or its ledger remembers this URL.
    internal bool HasLegacyContinuity(WebHookDestination destination) =>
        !MissingForm && destination.Generation == Guid.Empty && InheritingForm?.WebHookSigning.Find(destination.Key) == null;

    internal (WebHookEndpointConfig? Destination, string? InactiveOutcome) SelectDestination(string key)
    {
        var endpoints = Event?.WebHookEndpoints?.Where(e => !string.IsNullOrWhiteSpace(e?.Url)).ToArray() ?? [];
        var destination = Array.Find(endpoints, e => WebHookEndpointKey.Of(e.Url) == key);
        return (destination, Event switch
        {
            { IsEnabled: false } => "disabled",
            _ when endpoints.Length == 0 => "empty",
            _ when destination is null => "refused",
            _ => null
        });
    }
}
