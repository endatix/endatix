using Endatix.Core.UseCases.Identity.OAuth;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace Endatix.Api.Endpoints.Auth.OAuth;

/// <summary>Looks up the user code without deciding a grant.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0012")]
public sealed class InspectDevice : EndpointWithoutRequest<IResult>
{
    private sealed record Lookup(string UserCode);
    /// <inheritdoc/>
    public override void Configure()
    {
        Post(OAuthInteractionPaths.DEVICE_LOOKUP);
        Throttle(10, 60);
    }

    /// <inheritdoc/>
    public override async Task<IResult> ExecuteAsync(CancellationToken ct)
    {
        if (ConsentHttp.Service(HttpContext) is not { } service)
        {
            return TypedResults.NotFound();
        }

        if (await ConsentHttp.ReadAsync<Lookup>(HttpContext.Request, ct) is not { UserCode: { } code })
        {
            return TypedResults.BadRequest();
        }

        var result = await service.LookupAsync(code, ct);
        return result.IsSuccess ? TypedResults.Ok(new { interactionId = result.Value }) : ConsentHttp.Reply(result);
    }
}
