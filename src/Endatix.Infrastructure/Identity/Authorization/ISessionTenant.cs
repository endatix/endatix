using System.Security.Claims;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// The tenant whose access version a provider's sessions key on, when the provider reads a session's roles and lock in
/// another tenant than the token's own tenant claim.
/// </summary>
internal interface ISessionTenant
{
    /// <summary>The tenant for <paramref name="principal"/>, or null when this provider does not change it.</summary>
    long? For(ClaimsPrincipal principal);
}
