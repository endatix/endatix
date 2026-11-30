using Endatix.Core.UseCases.Identity.OAuth;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace Endatix.Api.Endpoints.Auth.OAuth;

/// <summary>Records one paired Hub decision on the original request.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0012")]
public sealed class DecideInteraction : EndpointWithoutRequest<IResult>
{
    /// <inheritdoc/>
    public override void Configure() => Post(OAuthInteractionPaths.INTERACTIONS + "{interactionId}/decision");

    /// <inheritdoc/>
    public override async Task<IResult> ExecuteAsync(CancellationToken ct)
    {
        if (ConsentHttp.Service(HttpContext) is not { } service)
        {
            return TypedResults.NotFound();
        }

        var choice = await ConsentHttp.ReadAsync<ConsentChoice>(HttpContext.Request, ct);
        return choice is null ? TypedResults.BadRequest() : ConsentHttp.Reply(await service.DecideAsync(Route<string>("interactionId")!, choice, ct));
    }
}
