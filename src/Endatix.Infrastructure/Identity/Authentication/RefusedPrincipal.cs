using System.Security.Claims;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// The principal of a request whose valid token may not be used: the account was locked or changed since the token was
/// issued, or its access could not be read. It has no authenticated identity, only a marker, so authorization
/// challenges (401) instead of forbidding.
/// </summary>
internal static class RefusedPrincipal
{
    private const string MARKER_CLAIM = "endatix:session_refused";

    public static ClaimsPrincipal Create() => new(new ClaimsIdentity([new Claim(MARKER_CLAIM, "true")]));

    public static bool IsRefused(ClaimsPrincipal? principal) => principal?.HasClaim(claim => claim.Type == MARKER_CLAIM) == true;
}
