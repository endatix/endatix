using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>Result of testing one configured destination. Contains no receiver address, headers or body.</summary>
[Experimental("ENDATIX0010")]
public sealed record WebHookTestResult(string Scope, string? DestinationKey, string Outcome);

/// <summary>Identifies a configured event destination on a form or the current tenant.</summary>
[Experimental("ENDATIX0010")]
public sealed record WebHookTestTarget(string EventName, string DestinationKey, long? FormId = null);

/// <summary>Resolves a sample and a destination in the current tenant at send time.</summary>
[Experimental("ENDATIX0010")]
public sealed class ConfiguredWebHookTest(
    WebHookEventConfigReader reader, WebHookSampleSender sender, ICurrentUserAuthorizationService authorization)
{
    /// <summary>Sends the catalogue sample once if the caller can manage the resolved destination.</summary>
    public async Task<Result<WebHookTestResult>> SendAsync(WebHookTestTarget target, CancellationToken ct)
    {
        var caller = await authorization.GetAuthorizationDataAsync(ct);
        var permission = target.FormId.HasValue ? Actions.Forms.Edit : Actions.Tenant.ManageSettings;
        if (!caller.IsSuccess || caller.Value.TenantId <= 0 || !caller.Value.HasPermission(permission))
        {
            return Result.Forbidden();
        }

        var lookup = new WebHookEventLookup(caller.Value.TenantId, target.EventName, target.FormId);
        var resolved = await reader.ResolveAsync(lookup, ct);
        if (resolved.MissingForm)
        {
            return Result.NotFound("Form not found.");
        }

        return resolved.Scope == "tenant" && !caller.Value.HasPermission(Actions.Tenant.ManageSettings)
            ? Result.Forbidden()
            : await TestAsync(target, resolved, ct);
    }

    private async Task<Result<WebHookTestResult>> TestAsync(WebHookTestTarget target, ResolvedWebHookEvent resolved, CancellationToken ct)
    {
        var sample = WebHookCatalogue.Events.SingleOrDefault(e => e.EventName == target.EventName);
        if (sample is null)
        {
            return Result.NotFound("Webhook event not found.");
        }

        var endpoints = resolved.Event?.WebHookEndpoints?.Where(e => !string.IsNullOrWhiteSpace(e?.Url)).ToArray() ?? [];
        var destination = Array.Find(endpoints, e => WebHookEndpointKey.Of(e.Url) == target.DestinationKey);
        var outcome = resolved.Event switch
        {
            { IsEnabled: false } => "disabled",
            _ when endpoints.Length == 0 => "empty",
            _ when destination is null => "refused",
            _ => await sender.SendAsync(sample, destination, ct)
        };
        return new WebHookTestResult(resolved.Scope, destination is null ? null : target.DestinationKey, outcome);
    }
}
