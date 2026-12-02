using System.Security.Claims;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Endatix.Infrastructure.Identity.Authorization.Exceptions;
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
/// Once it hydrates, it fails closed: a refused account, or access data that cannot be read (a database outage
/// included), returns <see cref="RefusedPrincipal"/>, and the request is answered 401. The refusal holds for the rest of
/// the request, as authorization authenticates again. When the strategy answers that the request does not fit the user
/// (no tenant, a tenant the user is not approved for, an incomplete external profile), the principal stays unhydrated
/// and the tenant check or the endpoint answers 403, as before.
/// </remarks>
internal sealed class ClaimsTransformer(
    IEnumerable<IAuthorizationStrategy> authorizationStrategies,
    IAuthorizationCache authorizationCache,
    ILogger<ClaimsTransformer> logger,
    IOptions<EndatixJwtOptions> endatixJwtOptions,
    IHttpContextAccessor httpContextAccessor) : IClaimsTransformation
{
    private static readonly object _refusedKey = new();

    /// <summary>Strategy answers about the request rather than the account or the data store.</summary>
    private static readonly HashSet<ResultStatus> _requestMismatch =
        [ResultStatus.Forbidden, ResultStatus.Invalid, ResultStatus.Conflict, ResultStatus.NotFound];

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

        if (httpContextAccessor.HttpContext?.Items.ContainsKey(_refusedKey) == true)
        {
            return RefusedPrincipal.Create();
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

    private async Task<ClaimsPrincipal> HydrateAsync(ClaimsPrincipal principal, string userId, IAuthorizationStrategy authorizationStrategy)
    {
        try
        {
            var authorizationData = await authorizationCache.GetOrCreateAsync(
                principal,
                cancellationToken => authorizationStrategy.GetAuthorizationDataAsync(principal, cancellationToken),
                CancellationToken.None);
            return authorizationData.AccountRefused ? Refuse() : WithIdentity(principal, authorizationData);
        }
        catch (AuthorizationDataUnavailableException ex) when (_requestMismatch.Contains(ex.Status))
        {
            logger.LogWarning("No authorization data for user {UserId}: {Reason}", userId, ex.Message);
            return principal;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Error getting authorization data for user {UserId} using strategy {AuthorizationStrategy}",
                userId,
                authorizationStrategy.GetType().Name);
            return Refuse();
        }
    }

    private ClaimsPrincipal Refuse()
    {
        httpContextAccessor.HttpContext?.Items.TryAdd(_refusedKey, true);
        return RefusedPrincipal.Create();
    }

    private static ClaimsPrincipal WithIdentity(ClaimsPrincipal principal, AuthorizationData authorizationData)
    {
        principal.AddIdentity(new AuthorizedIdentity(authorizationData));
        return principal;
    }
}
