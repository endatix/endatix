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
/// Once it hydrates, it fails closed with a <see cref="RefusedPrincipal"/>. A refused account (locked, changed since
/// the token was issued, or gone) is answered 401, so the client signs in again. Access data that cannot be read (a
/// database outage included) is answered 503 and nothing is cached, so the same token works once the data can be read
/// again. Either refusal holds for the rest of the request, as authorization authenticates again. When the strategy
/// answers that the request does not fit the user (no tenant, a tenant the user is not approved for, an incomplete
/// external profile), the principal stays unhydrated and the tenant check or the endpoint answers 403, as before. A
/// request the client abandoned is not logged as an error.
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
        if (!NeedsHydration(principal))
        {
            return principal;
        }

        if (httpContextAccessor.HttpContext?.Items.TryGetValue(_refusedKey, out var refused) == true)
        {
            return (ClaimsPrincipal)refused!;
        }

        var userId = principal.GetUserId();
        var authorizationStrategy = userId is null ? null : authorizationStrategies.FirstOrDefault(strategy => strategy.CanHandle(principal));
        if (authorizationStrategy is null)
        {
            logger.LogWarning(
                "Authenticated principal from issuer {Issuer} has no user id or authorization strategy; skipping hydration.",
                principal.GetIssuer() ?? "unknown");
            return principal;
        }

        return await HydrateAsync(principal, userId!, authorizationStrategy);
    }

    /// <summary>An authenticated principal not yet hydrated, from any issuer but ReBAC.</summary>
    private bool NeedsHydration(ClaimsPrincipal? principal) =>
        principal?.Identity is ClaimsIdentity { IsAuthenticated: true }
        && !principal.IsHydrated()
        && !string.Equals(principal.GetIssuer(), endatixJwtOptions.Value.ReBacIssuer, StringComparison.Ordinal);

    private async Task<ClaimsPrincipal> HydrateAsync(ClaimsPrincipal principal, string userId, IAuthorizationStrategy authorizationStrategy)
    {
        var requestAborted = httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        try
        {
            var authorizationData = await authorizationCache.GetOrCreateAsync(
                principal, cancellationToken => authorizationStrategy.GetAuthorizationDataAsync(principal, cancellationToken), requestAborted);
            return authorizationData.AccountRefused ? Refuse(RefusedPrincipal.Create()) : WithIdentity(principal, authorizationData);
        }
        catch (AuthorizationDataUnavailableException ex) when (_requestMismatch.Contains(ex.Status))
        {
            logger.LogWarning(ex, "No authorization data for user {UserId}: {Reason}", userId, ex.Message);
            return principal;
        }
        catch (AuthorizationDataUnavailableException ex) when (ex.Status == ResultStatus.Unauthorized)
        {
            logger.LogWarning(ex, "Request refused for user {UserId}: {Reason}", userId, ex.Message);
            return Refuse(RefusedPrincipal.Create());
        }
        catch (OperationCanceledException ex) when (requestAborted.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Request for user {UserId} was aborted while reading authorization data", userId);
            }

            return Refuse(RefusedPrincipal.CreateUnavailable());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting authorization data for user {UserId} using {AuthorizationStrategy}", userId, authorizationStrategy.GetType().Name);
            return Refuse(RefusedPrincipal.CreateUnavailable());
        }
    }

    /// <summary>Keeps <paramref name="refused"/> for the rest of the request, so a second authentication answers the same.</summary>
    private ClaimsPrincipal Refuse(ClaimsPrincipal refused)
    {
        httpContextAccessor.HttpContext?.Items.TryAdd(_refusedKey, refused);
        return refused;
    }

    private static ClaimsPrincipal WithIdentity(ClaimsPrincipal principal, AuthorizationData authorizationData)
    {
        principal.AddIdentity(new AuthorizedIdentity(authorizationData));
        return principal;
    }
}
