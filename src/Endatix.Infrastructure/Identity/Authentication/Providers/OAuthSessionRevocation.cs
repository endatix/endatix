using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthSessionRevocation(AppIdentityDbContext db, ILoginSessionStore store, IOpenIddictTokenManager tokens)
    : IOpenIddictServerHandler<HandleRevocationRequestContext>
{
    public async ValueTask HandleAsync(HandleRevocationRequestContext context)
    {
        var principal = context.GenericTokenPrincipal;
        if (principal is null || !principal.HasTokenType(TokenTypeIdentifiers.RefreshToken)
            || OAuthLoginGrant.Read(principal)?.BoundSession is not { } session
            || principal.GetAuthorizationId() is not { Length: > 0 } authorization)
        {
            context.Reject(Errors.UnsupportedTokenType);
            return;
        }
        // Lock the session before the grant, matching rotation. Both revocation writes are idempotent.
        var ct = context.CancellationToken;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await store.RevokeAsync(session, ct);
            await tokens.RevokeByAuthorizationIdAsync(authorization, ct);
            await transaction.CommitAsync(ct);
        });
    }
}
