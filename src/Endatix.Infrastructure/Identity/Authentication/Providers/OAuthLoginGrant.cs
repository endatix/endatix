using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Data.Config.AppIdentity;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

// Read only after OpenIddict has validated the protected grant.
internal sealed class OAuthLoginGrant
{
    private const string GENERATION = "endatix_renewal";
    internal ClaimsPrincipal Principal { get; }
    private readonly AccessTokenSession _account;

    private OAuthLoginGrant(ClaimsPrincipal principal, AccessTokenSession account) =>
        (Principal, _account) = (principal, account);

    internal static OAuthLoginGrant? Read(ClaimsPrincipal? principal)
    {
        if (principal is null || principal.GetClaim(ClaimNames.Actor) is not null || !principal.HasPresenter(OAuthCliRegistration.CLIENT))
        {
            return null;
        }
        var validUser = long.TryParse(principal.GetClaim(Claims.Subject), NumberStyles.None, CultureInfo.InvariantCulture, out var user);
        var validTenant = long.TryParse(principal.GetClaim(ClaimNames.TenantId), NumberStyles.None, CultureInfo.InvariantCulture, out var tenant);
        return validUser && validTenant && user > 0 && tenant > 0 ? new(principal, new(user, tenant, null)) : null;
    }

    internal AccessTokenSession? BoundSession =>
        Principal.GetClaim(Claims.ClientId) == OAuthCliRegistration.CLIENT
        && Guid.TryParseExact(Principal.GetClaim(JwtRegisteredClaimNames.Sid), "D", out var sid)
        && Guid.TryParseExact(Principal.GetClaim("session_context"), "D", out var context)
        ? _account with { Binding = new(sid, context, OAuthCliRegistration.CLIENT) } : null;

    internal async Task<bool> StartAsync(ILoginSessionStore store, (TokenDto Token, string? ApprovedScopes) renewal, CancellationToken ct)
    {
        var user = await store.FindUserAsync(_account.UserId, ct);
        if (user is null || user.IsExternal || !user.EmailConfirmed || user.TenantId != _account.TenantId)
        {
            return false;
        }
        var binding = new LoginSessionBinding(Guid.NewGuid(), Guid.NewGuid(), OAuthCliRegistration.CLIENT);
        var identity = (ClaimsIdentity)Principal.Identity!;
        identity.SetClaim(JwtRegisteredClaimNames.Sid, binding.SessionId.ToString("D"));
        identity.SetClaim("session_context", binding.ContextId.ToString("D"));
        identity.SetClaim(Claims.ClientId, binding.ClientId);
        var session = LoginSession.Start(user, binding, renewal.Token);
        if (renewal.ApprovedScopes is { } approved)
        {
            session.BindReviewedGrant(approved, renewal.Token.Token);
        }

        return await store.StartAsync(user, session, ct);
    }

    internal async Task<bool> RotateAsync(ILoginSessionStore store, (TokenDto Token, string? ApprovedScopes) renewal, CancellationToken ct) =>
        BoundSession is { } source && Principal.GetClaim(GENERATION) is { Length: 64 } generation
        && await store.RotateAsync(new RefreshExchange(source, generation, renewal.Token) { ApprovedScopeText = renewal.ApprovedScopes }, ct) == 1;

    internal void SetRenewalClaims(string generation)
    {
        var identity = (ClaimsIdentity)Principal.Identity!;
        identity.SetClaim(GENERATION, generation);
        identity.SetDestinations(claim => claim.Type is Claims.Subject or JwtRegisteredClaimNames.Sid or Claims.ClientId
            or ClaimNames.TenantId or "session_context" ? [Destinations.AccessToken] : []);
    }
}
