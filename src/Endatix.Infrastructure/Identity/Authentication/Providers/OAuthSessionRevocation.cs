using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthSessionRevocation(ILoginSessionStore store) : IOpenIddictServerHandler<HandleRevocationRequestContext>
{
    public async ValueTask HandleAsync(HandleRevocationRequestContext context)
    {
        var principal = context.GenericTokenPrincipal;
        if (principal is null || !principal.HasTokenType(TokenTypeIdentifiers.RefreshToken)
            || !OAuthTokenExchange.TryReadHomeAccount(principal, out var account)
            || OAuthTokenExchange.ReadBinding(principal, account) is not { } session)
        {
            context.Reject(Errors.UnsupportedTokenType);
            return;
        }
        // Revoke the login, not just the presented token. A racing rotation cannot leave
        // a usable successor; retries on a revoked row are idempotent.
        await store.RevokeAsync(session, context.CancellationToken);
    }
}
