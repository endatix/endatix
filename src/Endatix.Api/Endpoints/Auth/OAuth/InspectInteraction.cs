using Endatix.Core.UseCases.Identity.OAuth;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace Endatix.Api.Endpoints.Auth.OAuth;

/// <summary>Reads the pending display for the current authenticated native login.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0012")]
public sealed class InspectInteraction : EndpointWithoutRequest<IResult>
{
    /// <inheritdoc/>
    public override void Configure() => Get(OAuthInteractionPaths.INTERACTIONS + "{interactionId}");

    /// <inheritdoc/>
    public override async Task<IResult> ExecuteAsync(CancellationToken ct) =>
        ConsentHttp.Service(HttpContext) is { } service
            ? ConsentHttp.Reply(await service.InspectAsync(Route<string>("interactionId")!, ct))
            : TypedResults.NotFound();
}
