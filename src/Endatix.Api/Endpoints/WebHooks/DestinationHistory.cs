using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

[Experimental("ENDATIX0010")]
public abstract class DestinationHistory(WebHookDestinationManagement destinations)
    : EndpointWithoutRequest<Results<Ok<DeliveryHistory>, ProblemHttpResult>>
{
    protected abstract long? OwnerFormId { get; }

    public override async Task<Results<Ok<DeliveryHistory>, ProblemHttpResult>> ExecuteAsync(CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        var result = await destinations.HistoryAsync(new(Route<string>("destinationKey")!, OwnerFormId), ct);
        return TypedResultsBuilder.FromResult(result);
    }
}

[Experimental("ENDATIX0010")]
public sealed class FormDestinationHistory(WebHookDestinationManagement destinations) : DestinationHistory(destinations)
{
    protected override long? OwnerFormId => Route<long>("formId");
    public override void Configure()
    {
        Get("forms/{formId:long}/webhooks/{destinationKey}/deliveries");
        Permissions(Actions.Forms.Edit);
        Options(OAuthProductScope.ReadWebhooks.Attach);
        Summary(s => s.Summary = "List recent attempts for a form-owned destination");
    }
}

[Experimental("ENDATIX0010")]
public sealed class TenantDestinationHistory(WebHookDestinationManagement destinations) : DestinationHistory(destinations)
{
    protected override long? OwnerFormId => null;
    public override void Configure()
    {
        Get("tenant-settings/webhooks/{destinationKey}/deliveries");
        Permissions(Actions.Tenant.ManageSettings);
        Options(OAuthProductScope.ReadWebhooks.Attach);
        Summary(s => s.Summary = "List recent attempts for a tenant-owned destination");
    }
}
