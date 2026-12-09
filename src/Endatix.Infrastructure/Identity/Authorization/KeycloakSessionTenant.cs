using System.Security.Claims;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// A Keycloak session reads its roles and its lock in the configured default tenant, whatever tenant its token names,
/// so a token with a tenant keys on that tenant's access version. A token without one keeps the any-tenant row.
/// </summary>
internal sealed class KeycloakSessionTenant(AuthProviderRegistry authProviderRegistry, IOptions<KeycloakOptions> keycloakOptions)
    : ISessionTenant
{
    /// <inheritdoc />
    public long? For(ClaimsPrincipal principal)
    {
        var defaultTenantId = keycloakOptions.Value.DefaultTenantId;
        if (defaultTenantId <= 0 || principal.GetTenantId() <= 0 || principal.GetIssuer() is not { } issuer)
        {
            return null;
        }

        return authProviderRegistry.GetActiveProviders().FirstOrDefault(provider => provider.CanHandle(issuer, string.Empty))
            is KeycloakAuthProvider
            ? defaultTenantId
            : null;
    }
}
