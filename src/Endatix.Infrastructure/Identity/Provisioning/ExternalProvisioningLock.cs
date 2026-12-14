using Microsoft.Extensions.Caching.Memory;

namespace Endatix.Infrastructure.Identity.Provisioning;

/// <summary>
/// Best-effort, single-process lock for first-time external AppUser JIT provisioning.
/// </summary>
/// <remarks>
/// Uses an in-memory <see cref="MemoryCache"/> and <see cref="SemaphoreSlim"/> per
/// (tenantId, authProvider, externalSubjectId), so it only serializes concurrent provisioning
/// within one app instance. Multi-pod deployments can still race on the same key across nodes.
/// DB unique constraints and <see cref="ExternalAppUserProvisioner"/> recovery paths are the
/// authority under scale-out; this lock mainly reduces duplicate-key exceptions on a single node.
/// A distributed lock would only be warranted if first-login contention becomes noisy in production.
/// </remarks>
internal static class ExternalProvisioningLock
{
    private static readonly TimeSpan _slidingExpiration = TimeSpan.FromMinutes(30);
    private static readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private static readonly Lock _gate = new();

    /// <summary>
    /// Gets the process-local semaphore for the given external identity key.
    /// </summary>
    /// <param name="tenantId">The tenant ID.</param>
    /// <param name="authProvider">The authentication provider.</param>
    /// <param name="externalSubjectId">The external subject ID.</param>
    /// <returns>The process-local semaphore for the given external identity key.</returns>
    /// <remarks>
    /// <see cref="CacheExtensions.GetOrCreate{TItem}(IMemoryCache, object, Func{ICacheEntry, TItem})"/> is not atomic:
    /// two first requests would each create a semaphore, and the second would replace the one the first holds. The gate
    /// makes them share one. An evicted semaphore is not disposed: a request may still hold it, and a
    /// <see cref="SemaphoreSlim"/> whose wait handle was never read holds nothing to release.
    /// </remarks>
    public static SemaphoreSlim Get(long tenantId, string authProvider, string externalSubjectId)
    {
        var key = $"{tenantId}:{authProvider}:{externalSubjectId}";
        lock (_gate)
        {
            return _cache.GetOrCreate(key, CreateEntry)!;
        }
    }

    private static SemaphoreSlim CreateEntry(ICacheEntry entry)
    {
        entry.SlidingExpiration = _slidingExpiration;
        return new SemaphoreSlim(1, 1);
    }
}
