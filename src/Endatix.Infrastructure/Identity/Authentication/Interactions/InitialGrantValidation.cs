using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class InitialGrantValidation(InteractionStore store) : IOpenIddictServerHandler<HandleTokenRequestContext>
{
    internal const string INTERACTION_CLAIM = "endatix_consent_interaction";

    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        if (context.Request.IsRefreshTokenGrantType())
        {
            return;
        }

        var principal = context.AuthorizationCodePrincipal ?? context.DeviceCodePrincipal;
        var id = principal?.GetClaim(INTERACTION_CLAIM);
        var row = await store.Unexpired.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && i.Decision == "allow", context.CancellationToken);
        if (row is null || principal is null || !await store.IsActiveAsync(row.Login, context.CancellationToken)
            || !principal.GetResources().SequenceEqual([row.Resource]) || !principal.GetScopes().SequenceEqual(
                row.RenewalApproved ? [Scopes.OfflineAccess] : Array.Empty<string>()))
        {
            context.Reject(Errors.InvalidGrant);
        }
    }
}
