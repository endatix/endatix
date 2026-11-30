using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.WebHooks;

/// <summary>Tests a destination configured for the caller's tenant.</summary>
[Experimental("ENDATIX0010")]
public sealed class TestTenantDestination(ConfiguredWebHookTest test)
    : Endpoint<WebHookTestRequest, Results<Ok<WebHookTestResult>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("tenant-settings/webhooks/test");
        Permissions(Actions.Tenant.ManageSettings);
        Options(OAuthProductScope.TestWebhooks.Attach);
        Summary(s => s.Summary = "Send a synthetic event to a configured tenant destination");
        Description(b => b.Produces<WebHookTestResult>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<WebHookTestResult>, ProblemHttpResult>> ExecuteAsync(WebHookTestRequest req, CancellationToken ct)
    {
        var result = await test.SendAsync(new(req.EventName, req.DestinationKey), ct);
        return TypedResultsBuilder.FromResult(result).SetTypedResults<Ok<WebHookTestResult>, ProblemHttpResult>();
    }
}
