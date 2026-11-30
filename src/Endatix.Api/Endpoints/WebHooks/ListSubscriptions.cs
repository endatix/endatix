using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

internal static class SubscriptionRoutes
{
    internal const string FORM = "forms/{formId:long}/webhooks/subscriptions";
    internal const string TENANT = "tenant-settings/webhooks/subscriptions";
}

/// <summary>Lists event memberships without disclosing URLs or credentials.</summary>
[Experimental("ENDATIX0010")]
public abstract class ListSubscriptions(WebHookSubscriptions subscriptions)
    : EndpointWithoutRequest<Results<Ok<SubscriptionList>, ProblemHttpResult>>
{
    /// <summary>The form selected by the route, or null for tenant defaults.</summary>
    protected abstract long? OwnerFormId { get; }

    /// <summary>Configures the owner-specific read route.</summary>
    protected void ConfigureOwner(string route, string permission)
    {
        Get(route);
        Permissions(permission);
        Options(OAuthProductScope.ReadWebhooks.Attach);
        Summary(s => s.Summary = "List subscriptions on the effective owner without destination URLs or authentication");
        Description(b => b.Produces<SubscriptionList>().ProducesProblem(403).ProducesProblem(404).ProducesProblem(409));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<SubscriptionList>, ProblemHttpResult>> ExecuteAsync(CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        var result = await subscriptions.ListAsync(OwnerFormId, ct);
        if (result.IsSuccess)
        {
            HttpContext.SetWebHookTag(result.Value.WebHookVersion);
        }
        return TypedResultsBuilder.FromResult(result);
    }
}

/// <summary>Lists effective subscriptions for a form.</summary>
[Experimental("ENDATIX0010")]
public sealed class ListFormSubscriptions(WebHookSubscriptions subscriptions) : ListSubscriptions(subscriptions)
{
    /// <inheritdoc/>
    protected override long? OwnerFormId => Route<long>("formId");
    /// <inheritdoc/>
    public override void Configure() => ConfigureOwner(SubscriptionRoutes.FORM, Actions.Forms.View);
}

/// <summary>Lists tenant-owned subscriptions.</summary>
[Experimental("ENDATIX0010")]
public sealed class ListTenantSubscriptions(WebHookSubscriptions subscriptions) : ListSubscriptions(subscriptions)
{
    /// <inheritdoc/>
    protected override long? OwnerFormId => null;
    /// <inheritdoc/>
    public override void Configure() => ConfigureOwner(SubscriptionRoutes.TENANT, Actions.Tenant.ManageSettings);
}
