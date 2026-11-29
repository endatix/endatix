using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Identity.Authentication;

internal static class LoginSessionClaims
{
    private const string CONTEXT = "session_context";
    private const string CLIENT = "client_id";

    internal static void AddTo(List<Claim> claims, LoginSessionBinding? binding)
    {
        if (binding is null)
        {
            return;
        }

        claims.Add(new Claim(JwtRegisteredClaimNames.Sid, binding.SessionId.ToString("D")));
        claims.Add(new Claim(CONTEXT, binding.ContextId.ToString("D")));
        claims.Add(new Claim(CLIENT, binding.ClientId));
    }

    internal static Result<AccessTokenSession> Read(JwtPayload payload, AccessTokenSession session)
    {
        if (!payload.ContainsKey(JwtRegisteredClaimNames.Sid))
        {
            return payload.Keys.Any(IsDelegationOrBindingClaim)
                ? Invalid()
                : Result.Success(session);
        }

        if (!ReadId(payload, JwtRegisteredClaimNames.Sid, out var sid) || !ReadId(payload, CONTEXT, out var context)
            || !payload.TryGetValue(CLIENT, out var value) || value is not string client || string.IsNullOrWhiteSpace(client))
        {
            return Invalid();
        }

        return Bind(session, new(sid, context, client), payload);
    }

    private static AccessTokenSession Bind(AccessTokenSession session, LoginSessionBinding binding, JwtPayload payload) =>
        session with { Binding = binding, CarriesGrant = payload.Keys.Any(IsGrant) };

    internal static bool Matches(ClaimsIdentity identity, AccessTokenSession signed)
    {
        if (signed.Issuer is null || !identity.HasClaim(JwtRegisteredClaimNames.Iss, signed.Issuer))
        {
            return false;
        }

        // Compare claims on the identity used for authentication; supplemental authorization
        // identities may describe the same account while the presented bearer names another login.
        var claims = identity.Claims.Select(claim => new Claim(OriginalType(claim), claim.Value));
        var payload = new JwtPayload(claims);
        if (!MatchesAccount(payload, signed))
        {
            return false;
        }
        var authenticated = Read(payload, signed with { Binding = null });
        return authenticated.IsSuccess && authenticated.Value.Binding == signed.Binding;
    }

    private static bool MatchesAccount(JwtPayload payload, AccessTokenSession signed) =>
        ReadNumber(payload, JwtRegisteredClaimNames.Sub) == signed.UserId
        && ReadNumber(payload, ClaimNames.TenantId) == signed.TenantId
        && ReadNumber(payload, ClaimNames.Actor) == signed.ActorUserId;

    private static long? ReadNumber(JwtPayload claims, string name)
    {
        if (!claims.TryGetValue(name, out var value))
        {
            return null;
        }
        return long.TryParse(value as string, out var number) && number > 0 ? number : -1;
    }

    private static string OriginalType(Claim claim) =>
        claim.Properties.TryGetValue(JwtSecurityTokenHandler.ShortClaimTypeProperty, out var original) ? original : claim.Type;

    // A credential with a grant ceiling needs its issuer's grant check, never local-login fallback.
    internal static bool HasGrantClaims(ClaimsIdentity identity) =>
        identity.Claims.Any(claim => IsGrant(OriginalType(claim)));

    private static bool IsGrant(string key) => key is "scope" or "scp" or "azp";

    private static bool IsDelegationOrBindingClaim(string key) => key is CONTEXT or CLIENT or "scope" or "azp" or "scp";

    private static bool ReadId(JwtPayload payload, string name, out Guid id)
    {
        payload.TryGetValue(name, out var value);
        return Guid.TryParseExact(value as string, "D", out id) && id != Guid.Empty;
    }

    private static Result<AccessTokenSession> Invalid() => Result.Invalid(new ValidationError("Invalid access token"));
}
