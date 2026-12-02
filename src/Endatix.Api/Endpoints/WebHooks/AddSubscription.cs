using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Common;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

/// <summary>One event and the exact URL to register.</summary>
/// <param name="EventName">Snake-case name from the event catalogue.</param>
/// <param name="Url">Destination validated against the host's outbound policy.</param>
[Experimental("ENDATIX0010")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AddSubscriptionInput(string EventName, string Url);

/// <summary>Body binding for a form or tenant subscription.</summary>
[Experimental("ENDATIX0010")]
public sealed class AddSubscriptionRequest
{
    /// <summary>The complete membership input; ownership comes only from the route.</summary>
    [FromBody]
    public required AddSubscriptionInput Subscription { get; init; }
}

/// <summary>Adds one webhook membership without replacing settings on its owner.</summary>
[Experimental("ENDATIX0010")]
public abstract class AddSubscription(WebHookSubscriptions subscriptions)
    : Endpoint<AddSubscriptionRequest, Results<Ok<SubscriptionReceipt>, ProblemHttpResult>>
{
    /// <summary>The host's policy for registering private or local destinations.</summary>
    public OutboundAddressPolicy AddressPolicy { get; set; } = OutboundAddressPolicy.PublicOnly;

    /// <summary>The owner selected by the route.</summary>
    protected abstract long? OwnerFormId { get; }

    /// <summary>Configures the owner-specific write route.</summary>
    protected void ConfigureOwner(string route, string permission)
    {
        Post(route);
        Permissions(permission);
        Options(OAuthProductScope.ManageWebhooks.Attach);
        Summary(s => s.Summary = "Add one destination to an event on its configuration owner");
        Description(b => b.Produces<SubscriptionReceipt>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<SubscriptionReceipt>, ProblemHttpResult>> ExecuteAsync(AddSubscriptionRequest req, CancellationToken ct)
    {
        var change = WebHookSubscription.Add(req.Subscription?.EventName!, req.Subscription?.Url!, AddressPolicy);
        var result = change.IsSuccess
            ? await subscriptions.ChangeAsync(new(OwnerFormId, change.Value, WebHookRequestCondition.Condition(HttpContext)), ct)
            : change.ToErrorResult<SubscriptionReceipt>();
        if (result.IsSuccess)
        { HttpContext.SetWebHookTag(result.Value.WebHookVersion); }
        return TypedResultsBuilder.FromResult(result);
    }
}

/// <summary>Adds a membership to a form-owned configuration.</summary>
[Experimental("ENDATIX0010")]
public sealed class AddFormSubscription(WebHookSubscriptions subscriptions) : AddSubscription(subscriptions)
{
    /// <inheritdoc/>
    protected override long? OwnerFormId => Route<long>("formId");
    /// <inheritdoc/>
    public override void Configure() => ConfigureOwner(SubscriptionRoutes.FORM, Actions.Forms.Edit);
}

/// <summary>Adds a membership to the tenant defaults.</summary>
[Experimental("ENDATIX0010")]
public sealed class AddTenantSubscription(WebHookSubscriptions subscriptions) : AddSubscription(subscriptions)
{
    /// <inheritdoc/>
    protected override long? OwnerFormId => null;
    /// <inheritdoc/>
    public override void Configure() => ConfigureOwner(SubscriptionRoutes.TENANT, Actions.Tenant.ManageSettings);
}
