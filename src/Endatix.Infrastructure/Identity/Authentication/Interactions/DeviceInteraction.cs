using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class DeviceInteraction(OAuthPairing pairing, IOpenIddictTokenManager tokens, InteractionWrites writes) :
    IOpenIddictServerHandler<HandleDeviceAuthorizationRequestContext>,
    IOpenIddictServerHandler<ApplyDeviceAuthorizationResponseContext>
{
    public ValueTask HandleAsync(HandleDeviceAuthorizationRequestContext context)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        principal.SetResources(pairing.Resource.AbsoluteUri);
        principal.SetScopes(context.Request.GetScopes());
        principal.SetPresenters(context.Request.ClientId!);
        context.SignIn(principal);
        return default;
    }

    public async ValueTask HandleAsync(ApplyDeviceAuthorizationResponseContext context)
    {
        if (context.Response.Error is not null)
        {
            return;
        }

        var grant = await IssuedGrantAsync(context);
        var row = OAuthInteraction.Device(context.Request!, pairing, grant);
        if (!await writes.InsertAsync(row, context.CancellationToken) || !await writes.CommitAsync(context.CancellationToken))
        {
            context.Transaction.Response = new OpenIddictResponse { Error = Errors.TemporarilyUnavailable };
            return;
        }
        context.Response.VerificationUri = new Uri(pairing.Hub, "device").AbsoluteUri;
        context.Response.VerificationUriComplete = null;
        context.Response["interval"] = 5L;
    }

    private async Task<DeviceGrant> IssuedGrantAsync(ApplyDeviceAuthorizationResponseContext context)
    {
        var response = context.Response;
        var ct = context.CancellationToken;
        var token = await tokens.FindByReferenceIdAsync(response.DeviceCode!, ct);
        if (token is null || await tokens.GetIdAsync(token, ct) is not { } id)
        {
            throw new InvalidOperationException("Device authorization was not persisted.");
        }

        return new(response.UserCode!.Replace("-", "", StringComparison.Ordinal), response.DeviceCode!, id, context.Options.TimeProvider.GetUtcNow().UtcDateTime);
    }
}
