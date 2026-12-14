using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Caching;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Endatix.Infrastructure.Identity.Authorization.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Internal helper class for managing the authorization cache.
/// </summary>
/// <remarks>
/// Every key carries this deployment's prefix and the access versions of the request's tenant and of system roles
/// (and, for a session an actor runs in another tenant, of the actor's own tenant), read uncached in one query on each
/// lookup. A role change, or an account change (sign-out, a lock or unlock, a password reset or change), writes a new
/// access version for the tenant it belongs to as the last statement of its transaction, so every API instance misses
/// its old entries on the next request; <see cref="InvalidateAsync"/> only frees memory on the instance it runs
/// on. A refused account is cached like any entry (<see cref="AuthorizationData.AccountRefused"/>), so its next request
/// is refused without reading the account again. An entry lives at most 60 seconds and ends 10 seconds before its token (one
/// second at least), and is never served past the earliest expiry of the role permissions it holds.
/// </remarks>
internal class AuthorizationCache(
    HybridCache hybridCache,
    IDateTimeProvider dateTimeProvider,
    IHttpContextAccessor httpContextAccessor,
    IOptions<EndatixJwtOptions> endatixJwtOptions,
    IAccessVersionStore accessVersionStore,
    IEnumerable<ISessionTenant>? sessionTenants = null) : IAuthorizationCache
{
    /// <summary>The longest an entry lives, which bounds a change that skips the save hook.</summary>
    private static readonly TimeSpan _maxEntryLifetime = TimeSpan.FromSeconds(60);

    private const short ETAG_LENGTH = 12;

    // Older entries do not distinguish an unmapped subject from a missing local-account field.
    private const string JWT_AUTH_DATA_CACHE_KEY_PREFIX = "jwt_auth:v2";
    private const string USER_AUTH_DATA_CACHE_KEY_PREFIX = "usr_auth:v2";

    // Cache tags
    private const string ALL_AUTH_DATA_TAG = "auth_data:all";

    private static readonly TimeSpan _cacheExpiryBuffer = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _minEntryLifetime = TimeSpan.FromSeconds(1);

    /// <summary>How many builds a lapsed entry gets before the request fails.</summary>
    private const int MAX_REBUILDS = 2;

    /// <inheritdoc />
    public async Task<AuthorizationData> GetOrCreateAsync(ClaimsPrincipal principal, Func<CancellationToken, Task<Result<AuthorizationData>>> dataFactory, CancellationToken cancellationToken)
    {
        var userId = principal.GetUserId() ?? throw new InvalidOperationException("Principal must have a user ID");
        var tenantId = SessionTenantOf(principal);
        var accessToken = BearerAccessTokenResolver.Resolve(httpContextAccessor);
        var claimIdentityId = !string.IsNullOrWhiteSpace(accessToken)
            ? accessToken
            : principal.FindFirst(JwtRegisteredClaimNames.Jti)?.Value ?? $"jti_{userId}_{tenantId}";
        var cacheKeyTokenPart = CacheKeyFingerprint.ComputeHmacSha256Hex(
            claimIdentityId,
            endatixJwtOptions.Value.SigningKey);
        var versions = await accessVersionStore.ReadAsync(tenantId, cancellationToken, principal.GetActorUserId());

        return await GetOrCreateEntryAsync(
            new CacheEntry(GetClaimsCacheKey(versions, cacheKeyTokenPart), ComputeLifetime(principal), GetAuthDataCacheTags(userId, tenantId)),
            dataFactory,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AuthorizationData> GetOrCreateAsync(string userId, long tenantId, ClaimsPrincipal? principal, Func<CancellationToken, Task<Result<AuthorizationData>>> dataFactory, CancellationToken cancellationToken)
    {
        var versions = await accessVersionStore.ReadAsync(tenantId, cancellationToken, principal?.GetActorUserId());

        return await GetOrCreateEntryAsync(
            new CacheEntry(GetUserAuthDataCacheKey(versions, userId, tenantId), ComputeLifetime(principal), GetAuthDataCacheTags(userId, tenantId)),
            dataFactory,
            cancellationToken);
    }

    /// <summary>
    /// The tenant whose access version the session keys on: the one its provider reads its roles and lock in, else the
    /// token's tenant claim.
    /// </summary>
    private long SessionTenantOf(ClaimsPrincipal principal) =>
        sessionTenants?.Select(sessionTenant => sessionTenant.For(principal)).FirstOrDefault(tenantId => tenantId is not null)
            ?? principal.GetTenantId();

    /// <summary>
    /// Serves the entry, building it on a miss. An entry past its own <see cref="AuthorizationData.ExpiresAt"/> (a role
    /// permission it holds has lapsed) counts as a miss: HybridCache fixes an entry's lifetime before the data is
    /// built, so the data carries the shorter bound itself. The build runs inline in the request, with the request's
    /// context and scope, and takes the caller's token: HybridCache runs a build whose token can be cancelled in the
    /// background, where the request's <see cref="HttpContext"/> (the bearer token a strategy reads) is gone. An aborted
    /// request cancels its own build, waits for it to stop before its scope ends, and nothing is cached. A request
    /// waiting on another request's build stops waiting as soon as it is aborted.
    /// </summary>
    private async Task<AuthorizationData> GetOrCreateEntryAsync(
        CacheEntry entry,
        Func<CancellationToken, Task<Result<AuthorizationData>>> dataFactory,
        CancellationToken cancellationToken)
    {
        var building = false;
        var pending = hybridCache.GetOrCreateAsync(
            entry.Key,
            async _ =>
            {
                building = true;
                return await BuildAsync(dataFactory, entry.Lifetime, cancellationToken);
            },
            entry.Options,
            entry.Tags,
            CancellationToken.None).AsTask();
        AuthorizationData cached;
        try
        {
            cached = await pending.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (building)
        {
            await Task.WhenAny(pending);
            throw;
        }

        return cached.ExpiresAt > dateTimeProvider.Now.UtcDateTime
            ? cached
            : await RebuildAsync(entry, dataFactory, cancellationToken);
    }

    /// <summary>
    /// Replaces an entry whose data has lapsed with freshly built data. Data whose deadline passes while it is built or
    /// stored gets one more build; data that is still past its deadline is never served, and is never stored.
    /// </summary>
    private async Task<AuthorizationData> RebuildAsync(
        CacheEntry entry,
        Func<CancellationToken, Task<Result<AuthorizationData>>> dataFactory,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MAX_REBUILDS; attempt++)
        {
            var rebuilt = await BuildAsync(dataFactory, entry.Lifetime, cancellationToken);
            if (!IsCurrent(rebuilt))
            {
                continue;
            }

            await hybridCache.SetAsync(entry.Key, rebuilt, entry.Options, entry.Tags, CancellationToken.None);
            if (IsCurrent(rebuilt))
            {
                return rebuilt;
            }
        }

        throw new InvalidOperationException("The authorization data expired while it was being refreshed.");
    }

    private bool IsCurrent(AuthorizationData data) => data.ExpiresAt > dateTimeProvider.Now.UtcDateTime;

    /// <summary>
    /// Builds the data and stamps it with the time it stops being served. The entry's lifetime starts when the build
    /// completes, so a slow build never stamps data that is already past its entry's end.
    /// </summary>
    private async Task<AuthorizationData> BuildAsync(
        Func<CancellationToken, Task<Result<AuthorizationData>>> dataFactory,
        TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        var result = await dataFactory(cancellationToken);
        if (result is null || !result.IsSuccess)
        {
            throw new AuthorizationDataUnavailableException(
                result?.Status ?? ResultStatus.Error,
                result?.Errors.FirstOrDefault() ?? "Failed to get authorization data for user");
        }

        var now = dateTimeProvider.Now.UtcDateTime;

        var expiresAt = EarlierOf(now.Add(lifetime), result.Value.ExpiresAt);
        return result.Value.WithCacheMetadata(now, expiresAt, GenerateETag(result.Value));
    }

    /// <summary>The entry's end, or the earliest permission expiry the data carries when that comes first.</summary>
    private static DateTime EarlierOf(DateTime entryEnd, DateTime permissionsExpireAt) =>
        permissionsExpireAt != default && permissionsExpireAt < entryEnd ? permissionsExpireAt : entryEnd;

    /// <summary>One cache entry's key, lifetime and tags.</summary>
    private readonly record struct CacheEntry(string Key, TimeSpan Lifetime, string[] Tags)
    {
        /// <summary>The entry lives <see cref="Lifetime"/> in both cache levels.</summary>
        public HybridCacheEntryOptions Options => new() { Expiration = Lifetime, LocalCacheExpiration = Lifetime };
    }

    /// <inheritdoc />
    public async Task InvalidateAsync(string userId, long tenantId, CancellationToken cancellationToken)
    {
        await hybridCache.RemoveByTagAsync(GetUserAuthDataTag(userId), cancellationToken);
        await hybridCache.RemoveByTagAsync(GetUserTenantAuthDataTag(userId, tenantId), cancellationToken);
    }

    /// <inheritdoc />
    public async Task InvalidateAllAsync(CancellationToken cancellationToken)
    {
        await hybridCache.RemoveByTagAsync(AllAuthDataCacheTags, cancellationToken);
    }

    /// <summary>Per-token key; the access versions in it retire every entry when an authorization input changes.</summary>
    private static string GetClaimsCacheKey(AccessVersionKey versions, string tokenPart) =>
        $"{versions.Prefix}:{JWT_AUTH_DATA_CACHE_KEY_PREFIX}:{versions.Versions}:{tokenPart}";

    /// <summary>Per-user-and-tenant key; the access versions in it retire every entry when an authorization input changes.</summary>
    private static string GetUserAuthDataCacheKey(AccessVersionKey versions, string userId, long tenantId) =>
        $"{versions.Prefix}:{USER_AUTH_DATA_CACHE_KEY_PREFIX}:{versions.Versions}:{userId}:{tenantId}";

    private static string GetUserAuthDataTag(string userId) => $"auth_data:user:{userId}";

    private static string GetUserTenantAuthDataTag(string userId, long tenantId) => $"auth_data:user:{userId}:tenant:{tenantId}";

    // Cache tag for all authorization data
    private static string[] AllAuthDataCacheTags => [ALL_AUTH_DATA_TAG];

    private static string[] GetAuthDataCacheTags(string userId, long tenantId) =>
    [
        ALL_AUTH_DATA_TAG,
        GetUserAuthDataTag(userId),
        GetUserTenantAuthDataTag(userId, tenantId)
    ];

    /// <summary>
    /// How long an entry lives: 60 seconds, or less when the principal's token expires sooner. The entry ends 10 seconds
    /// before the token; a token already inside that buffer gets a one-second entry, never a full one.
    /// </summary>
    private TimeSpan ComputeLifetime(ClaimsPrincipal? principal)
    {
        var expClaim = principal?.FindFirst(JwtRegisteredClaimNames.Exp)?.Value;
        if (expClaim is null || !long.TryParse(expClaim, out var expirySeconds))
        {
            return _maxEntryLifetime;
        }

        var timeUntilExpiry = DateTimeOffset.FromUnixTimeSeconds(expirySeconds) - dateTimeProvider.Now - _cacheExpiryBuffer;
        return TimeSpan.FromTicks(Math.Clamp(timeUntilExpiry.Ticks, _minEntryLifetime.Ticks, _maxEntryLifetime.Ticks));
    }

    /// <summary>
    /// Generates an ETag for authorization data based on its content.
    /// Centralized ETag generation ensures consistency across all strategies.
    /// </summary>
    private static string GenerateETag(AuthorizationData data)
    {
        var sortedRoles = string.Join(",", data.Roles.OrderBy(r => r).ToArray());
        var sortedPermissions = string.Join(",", data.Permissions.OrderBy(p => p).ToArray());
        var refused = data.AccountRefused ? ":refused" : string.Empty;
        var content = $"{data.UserId}:{data.TenantId}:{sortedRoles}:{sortedPermissions}{refused}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));

        var shortETag = Convert.ToBase64String(hash)[..ETAG_LENGTH];
        return shortETag;
    }
}
