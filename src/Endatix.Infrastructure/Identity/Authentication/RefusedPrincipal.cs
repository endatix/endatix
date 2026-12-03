using System.Security.Claims;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// The principal of a request whose valid token may not be used now. It has no authenticated identity, only a marker
/// that says why: the session has ended (the account was locked or changed since the token was issued, or no longer
/// exists), or the account could not be read. Authorization answers the first with 401 and the second with 503.
/// </summary>
internal static class RefusedPrincipal
{
    private const string MARKER_CLAIM = "endatix:session_refused";
    private const string ENDED = "ended";
    private const string UNAVAILABLE = "unavailable";

    /// <summary>The session has ended: the client must sign in again.</summary>
    public static ClaimsPrincipal Create() => WithMarker(ENDED);

    /// <summary>The account could not be read: the token may still be good, so the client should retry.</summary>
    public static ClaimsPrincipal CreateUnavailable() => WithMarker(UNAVAILABLE);

    /// <summary>Either kind of refusal.</summary>
    public static bool IsRefused(ClaimsPrincipal? principal) => principal?.HasClaim(claim => claim.Type == MARKER_CLAIM) == true;

    /// <summary>A refusal because the account could not be read.</summary>
    public static bool IsUnavailable(ClaimsPrincipal? principal) => principal?.HasClaim(MARKER_CLAIM, UNAVAILABLE) == true;

    private static ClaimsPrincipal WithMarker(string value) => new(new ClaimsIdentity([new Claim(MARKER_CLAIM, value)]));
}
