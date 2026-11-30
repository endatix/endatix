using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class DeviceInteraction(InteractionStore store, OAuthPairing pairing, IOpenIddictTokenManager tokens) :
    IOpenIddictServerHandler<HandleDeviceAuthorizationRequestContext>,
    IOpenIddictServerHandler<ApplyDeviceAuthorizationResponseContext>,
    IOpenIddictServerHandler<ExtractTokenRequestContext>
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

        var grant = await IssuedGrantAsync(context.Response, context.CancellationToken);
        var row = OAuthInteraction.Device(context.Request!, pairing, grant);
        if (!await store.AddAsync(row, context.CancellationToken))
        {
            context.Transaction.Response = new OpenIddictResponse { Error = Errors.TemporarilyUnavailable };
            return;
        }
        context.Response.VerificationUri = new Uri(pairing.Hub, "device").AbsoluteUri;
        context.Response.VerificationUriComplete = null;
        context.Response["interval"] = 5L;
    }

    public async ValueTask HandleAsync(ExtractTokenRequestContext context)
    {
        if (context.Request?.IsDeviceCodeGrantType() != true || context.Request.DeviceCode is not { Length: > 0 and < 2048 } code)
        {
            return;
        }

        if (await ShouldSlowDownAsync(code, context.CancellationToken))
        {
            context.Reject(Errors.SlowDown);
        }
    }

    private async Task<bool> ShouldSlowDownAsync(string code, CancellationToken ct)
    {
        var now = store.Now;
        var digest = OAuthInteraction.Digest(code);
        var pending = store.Live.Where(i => i.DeviceHash == digest && i.Decision == null);
        if (await pending.Where(i => i.NextPoll <= now).ExecuteUpdateAsync(u =>
            u.SetProperty(i => i.NextPoll, i => now.AddSeconds(i.PollSeconds)), ct) == 1)
        {
            return false;
        }

        return await pending.ExecuteUpdateAsync(u => u
            .SetProperty(i => i.NextPoll, i => now.AddSeconds(i.PollSeconds + 5))
            .SetProperty(i => i.PollSeconds, i => i.PollSeconds < 600 ? i.PollSeconds + 5 : 600), ct) != 0;
    }

    private async Task<DeviceGrant> IssuedGrantAsync(OpenIddictResponse response, CancellationToken ct)
    {
        var token = await tokens.FindByReferenceIdAsync(response.DeviceCode!, ct);
        if (token is null || await tokens.GetIdAsync(token, ct) is not { } id)
        {
            throw new InvalidOperationException("Device authorization was not persisted.");
        }

        return new(response.UserCode!.Replace("-", "", StringComparison.Ordinal), response.DeviceCode!, id, store.Now);
    }
}
