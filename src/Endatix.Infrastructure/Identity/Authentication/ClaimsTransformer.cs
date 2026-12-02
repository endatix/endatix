using System.Security.Claims;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Endatix.Infrastructure.Multitenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// Transforms claims principal by enriching them with user permissions and roles from the database.
/// This enables FastEndpoints' built-in authorization to work with our RBAC system.
/// </summary>
/// <remarks>
/// Fails closed: a refused account, or access data that cannot be read, returns <see cref="RefusedPrincipal"/>, so the
/// request is answered 401. A user refused access to the tenant keeps today's answer, 403 with the approval message.
/// </remarks>
internal sealed class ClaimsTransformer(
    IEnumerable<IAuthorizationStrategy> authorizationStrategies,
    IAuthorizationCache authorizationCache,
    ILogger<ClaimsTransformer> logger,
    IOptions<EndatixJwtOptions> endatixJwtOptions,
    IHttpContextAccessor httpContextAccessor) : IClaimsTransformation
{
    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal?.Identity is not ClaimsIdentity identity || !identity.IsAuthenticated)
        {
            return principal!;
        }

        if (principal.IsHydrated())
        {
            return principal;
        }

        if (string.Equals(principal.GetIssuer(), endatixJwtOptions.Value.ReBacIssuer, StringComparison.Ordinal))
        {
            return principal;
        }

        var userId = principal.GetUserId();
        if (userId is null)
        {
            logger.LogWarning("Authenticated principal missing user id; skipping hydrating claims with authorization data.");
            return principal;
        }

        var authorizationStrategy = authorizationStrategies.FirstOrDefault(strategy => strategy.CanHandle(principal));
        if (authorizationStrategy is null)
        {
            logger.LogWarning("No authorization strategy found for issuer {Issuer}", principal.GetIssuer() ?? "unknown");
            return principal;
        }

        return await HydrateAsync(principal, userId, authorizationStrategy);
    }

    private async Task<ClaimsPrincipal> HydrateAsync(
        ClaimsPrincipal principal,
        string userId,
        IAuthorizationStrategy authorizationStrategy,
        CancellationToken cancellationToken = default)
    {
        AuthorizationData authorizationData;
        try
        {
            authorizationData = await authorizationCache.GetOrCreateAsync(
                principal,
                async _ => await authorizationStrategy.GetAuthorizationDataAsync(principal, cancellationToken),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error getting authorization data for user {UserId} using strategy {AuthorizationStrategy}",
                userId,
                authorizationStrategy.GetType().Name);
            return IsDeniedTenantAccess() ? principal : RefusedPrincipal.Create();
        }

        if (authorizationData.AccountRefused)
        {
            return RefusedPrincipal.Create();
        }

        principal.AddIdentity(new AuthorizedIdentity(authorizationData));
        return principal;
    }

    /// <summary>Sign-in refused the user access to the tenant; the tenant check answers with the approval message.</summary>
    private bool IsDeniedTenantAccess() =>
        httpContextAccessor.HttpContext is { } context && TenantAccessDenial.IsMarked(context);
}
