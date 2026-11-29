using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Data.Config.AppIdentity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

// OpenIddict validates the protected code/verifier or refresh grant before this handler.
// The renewal generation lives only in protected grants; the identity row keeps its digest.
internal sealed class OAuthTokenExchange(AppIdentityDbContext db, ILoginSessionStore store, ILoginSessions sessions)
    : IOpenIddictServerHandler<HandleTokenRequestContext>, IOpenIddictServerHandler<ApplyTokenResponseContext>
{
    private const string GENERATION = "endatix_renewal";
    private IDbContextTransaction? _transaction;

    public async ValueTask HandleAsync(HandleTokenRequestContext context)
    {
        var principal = context.AuthorizationCodePrincipal ?? context.RefreshTokenPrincipal;
        if (sessions is not LoginSessions || principal?.Identity is not ClaimsIdentity identity ||
            !TryReadHomeAccount(principal, out var account))
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }

        var ct = context.CancellationToken;
        _transaction = await db.Database.BeginTransactionAsync(ct);
        var replacement = new TokenDto(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            DateTime.UtcNow.Add(context.Options.RefreshTokenLifetime!.Value));
        var valid = context.Request.IsAuthorizationCodeGrantType()
            ? await StartAsync(identity, account, replacement, ct)
            : await RotateAsync(principal, account, replacement, ct);
        if (!valid)
        {
            context.Reject(Errors.InvalidGrant);
            return;
        }
        identity.SetClaim(GENERATION, replacement.Token);
        identity.SetDestinations(claim => claim.Type is Claims.Subject or JwtRegisteredClaimNames.Sid or Claims.ClientId
            or ClaimNames.TenantId or "session_context" ? [Destinations.AccessToken] : []);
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
            await _transaction.CommitAsync(context.CancellationToken);
        }
        await _transaction.DisposeAsync();
        _transaction = null;
    }

    private async Task<bool> StartAsync(ClaimsIdentity identity, AccessTokenSession account, TokenDto replacement, CancellationToken ct)
    {
        var user = await store.FindUserAsync(account.UserId, ct);
        if (user is null || user.IsExternal || !user.EmailConfirmed || user.TenantId != account.TenantId)
        {
            return false;
        }
        var binding = new LoginSessionBinding(Guid.NewGuid(), Guid.NewGuid(), OAuthCliRegistration.CLIENT);
        identity.SetClaim(JwtRegisteredClaimNames.Sid, binding.SessionId.ToString("D"));
        identity.SetClaim("session_context", binding.ContextId.ToString("D"));
        identity.SetClaim(Claims.ClientId, binding.ClientId);
        return await store.StartAsync(user, LoginSession.Start(user, binding, replacement), ct);
    }

    private async Task<bool> RotateAsync(ClaimsPrincipal principal, AccessTokenSession account, TokenDto replacement, CancellationToken ct)
    {
        var source = ReadBinding(principal, account);
        return source is not null && principal.GetClaim(GENERATION) is { Length: 64 } generation
            && await store.RotateAsync(new RefreshExchange(source, generation, replacement), ct) == 1;
    }

    internal static bool TryReadHomeAccount(ClaimsPrincipal principal, out AccessTokenSession account)
    {
        var validUser = long.TryParse(principal.GetClaim(Claims.Subject), NumberStyles.None, CultureInfo.InvariantCulture, out var user);
        var validTenant = long.TryParse(principal.GetClaim(ClaimNames.TenantId), NumberStyles.None, CultureInfo.InvariantCulture, out var tenant);
        account = new AccessTokenSession(user, tenant, null);
        return validUser && validTenant && user > 0 && tenant > 0 && principal.GetClaim(ClaimNames.Actor) is null
            && principal.HasPresenter(OAuthCliRegistration.CLIENT);
    }

    internal static AccessTokenSession? ReadBinding(ClaimsPrincipal principal, AccessTokenSession account) =>
        principal.GetClaim(Claims.ClientId) == OAuthCliRegistration.CLIENT
        && Guid.TryParseExact(principal.GetClaim(JwtRegisteredClaimNames.Sid), "D", out var sid)
        && Guid.TryParseExact(principal.GetClaim("session_context"), "D", out var context)
        ? account with { Binding = new(sid, context, OAuthCliRegistration.CLIENT) } : null;
}
