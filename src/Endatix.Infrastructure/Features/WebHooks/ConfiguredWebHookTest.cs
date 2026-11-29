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

        return await TestAsync(target, caller.Value, ct);
    }

    private async Task<Result<WebHookTestResult>> TestAsync(WebHookTestTarget target, AuthorizationData caller, CancellationToken ct)
    {
        var sample = WebHookCatalogue.Events.SingleOrDefault(e => e.EventName == target.EventName);
        if (sample is null)
        {
            return Result.NotFound("Webhook event not found.");
        }

        var resolved = await reader.ResolveAsync(new(caller.TenantId, sample.EventName, target.FormId), ct);
        if (AccessError(resolved, caller) is { } error)
        {
            return error;
        }

        var (destination, inactive) = resolved.SelectDestination(target.DestinationKey);
        var outcome = inactive ?? await sender.SendAsync(sample, () => TaskInstructions.ForDestination(destination!, resolved.Bind(target.DestinationKey)), ct);
        return new WebHookTestResult(resolved.Scope, destination is null ? null : target.DestinationKey, outcome);
    }

    private static Result? AccessError(ResolvedWebHookEvent resolved, AuthorizationData caller) => resolved switch
    {
        { MissingForm: true } => Result.NotFound("Form not found."),
        { Scope: "tenant" } when !caller.HasPermission(Actions.Tenant.ManageSettings) => Result.Forbidden(),
        _ => null
    };
}
