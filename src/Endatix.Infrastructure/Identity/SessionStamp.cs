using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// The session stamp an access token carries: a short hash of the user's security stamp, so the raw stamp never
/// leaves the server. A sign-out, a lock, an unlock or a password change rotates the security stamp, which ends every
/// session that carries the old one.
/// </summary>
internal static class SessionStamp
{
    private const int LENGTH = 22;

    public static string Of(string? securityStamp)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(securityStamp ?? string.Empty));
        return WebEncoders.Base64UrlEncode(hash)[..LENGTH];
    }

    /// <summary>A token without a stamp, issued before sessions carried one, matches.</summary>
    public static bool Matches(string? sessionStamp, string? securityStamp) =>
        sessionStamp is null || CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(sessionStamp),
            Encoding.UTF8.GetBytes(Of(securityStamp)));
}
