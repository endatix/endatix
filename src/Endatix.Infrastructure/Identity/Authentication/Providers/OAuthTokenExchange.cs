using System.Security.Claims;
using System.Security.Cryptography;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

// OpenIddict validates the protected code/verifier or refresh grant before this handler.
// The renewal generation lives only in protected grants; the identity row keeps its digest.
internal sealed class OAuthTokenExchange(AppIdentityDbContext db, ILoginSessionStore store, InitialGrantValidation approval)
    : IOpenIddictServerHandler<HandleTokenRequestContext>, IOpenIddictServerHandler<ApplyTokenResponseContext>
{
    private IDbContextTransaction? _transaction;

    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        var principal = context.AuthorizationCodePrincipal ?? context.DeviceCodePrincipal ?? context.RefreshTokenPrincipal;
        if (!approval.SupportsNativeSessions || principal?.Identity is not ClaimsIdentity || OAuthLoginGrant.Read(principal) is not { } grant)
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }

        _transaction = await db.Database.BeginTransactionAsync(context.CancellationToken);
        if (!await approval.AllowsAsync(context, principal) || !await RenewAsync(context, grant))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        context.SignIn(principal);
    }

    // Commit before the response writer. Disposing the scoped context also rolls back an
    // interrupted request that never reaches the response event.
    public async ValueTask HandleAsync(ApplyTokenResponseContext context)
    {
        if (_transaction is null)
        {
            return;
        }
        if (context.Response.Error is null && context.Response.AccessToken is not null)
        {
            if (approval.MayCommit)
            {
                await _transaction.CommitAsync(context.CancellationToken);
            }
            else
            {
                context.Transaction.Response = new OpenIddictResponse { Error = Errors.InvalidGrant };
            }
        }
        await _transaction.DisposeAsync();
        _transaction = null;
    }

    private async Task<bool> RenewAsync(HandleTokenRequestContext context, OAuthLoginGrant grant)
    {
        var replacement = new TokenDto(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            DateTime.UtcNow.Add(context.Options.RefreshTokenLifetime!.Value));
        var valid = !context.Request.IsRefreshTokenGrantType()
            ? await grant.StartAsync(store, replacement, context.CancellationToken)
            : await grant.RotateAsync(store, replacement, context.CancellationToken);
        if (valid)
        {
            grant.SetRenewalClaims(replacement.Token);
        }
        return valid;
    }
}
