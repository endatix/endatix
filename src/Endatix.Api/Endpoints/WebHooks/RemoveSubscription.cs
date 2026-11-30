using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

/// <summary>Removes one membership by event name and opaque destination key.</summary>
[Experimental("ENDATIX0010")]
public abstract class RemoveSubscription(WebHookSubscriptions subscriptions)
    : EndpointWithoutRequest<Results<Ok<SubscriptionReceipt>, ProblemHttpResult>>
{
    /// <summary>The owner selected by the route.</summary>
    protected abstract long? OwnerFormId { get; }

    /// <summary>Configures the owner-specific removal route.</summary>
    protected void ConfigureOwner(string route, string permission)
    {
        const string selector = "/{eventName}/{destinationKey}";
        Delete(route + selector);
        Permissions(permission);
        Options(OAuthProductScope.ManageWebhooks.Attach);
        Summary(s => s.Summary = "Remove one event membership on its configuration owner");
        Description(b => b.Produces<SubscriptionReceipt>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<SubscriptionReceipt>, ProblemHttpResult>> ExecuteAsync(CancellationToken ct)
    {
        var change = WebHookSubscription.Remove(Route<string>("eventName")!, Route<string>("destinationKey")!);
        var result = change.IsSuccess
            ? await subscriptions.ChangeAsync(new(OwnerFormId, change.Value, WebHookRequestCondition.Condition(HttpContext)), ct)
            : change.ToErrorResult<SubscriptionReceipt>();
        if (result.IsSuccess)
        { HttpContext.SetWebHookTag(result.Value.WebHookVersion); }
        return TypedResultsBuilder.FromResult(result);
    }
}

/// <summary>Removes a membership from a form-owned configuration.</summary>
[Experimental("ENDATIX0010")]
public sealed class RemoveFormSubscription(WebHookSubscriptions subscriptions) : RemoveSubscription(subscriptions)
{
    /// <inheritdoc/>
    protected override long? OwnerFormId => Route<long>("formId");
    /// <inheritdoc/>
    public override void Configure() => ConfigureOwner(SubscriptionRoutes.FORM, Actions.Forms.Edit);
}

/// <summary>Removes a membership from the tenant defaults.</summary>
[Experimental("ENDATIX0010")]
public sealed class RemoveTenantSubscription(WebHookSubscriptions subscriptions) : RemoveSubscription(subscriptions)
{
    /// <inheritdoc/>
    protected override long? OwnerFormId => null;
    /// <inheritdoc/>
    public override void Configure() => ConfigureOwner(SubscriptionRoutes.TENANT, Actions.Tenant.ManageSettings);
}
