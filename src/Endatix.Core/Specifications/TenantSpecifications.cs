using Ardalis.Specification;
using Endatix.Core.Common;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>
/// Specifications for platform-scoped Tenant reads and writes.
/// </summary>
/// <remarks>
/// The acting PlatformAdmin carries their own tenant context, so these specifications ignore the global
/// tenant filter that would otherwise hide the target tenant's settings row (<see cref="TenantSettings"/>
/// is tenant-owned).
/// </remarks>
public static class TenantSpecifications
{
    /// <summary>
    /// Matches any tenant holding the given short URL, including soft-deleted rows (unique index is unfiltered).
    /// </summary>
    public sealed class ExistsByShortUrlSpec : Specification<Tenant>
    {
        public ExistsByShortUrlSpec(string shortUrl)
        {
            var normalized = ShortUrl.Normalize(shortUrl);
            Query
                .IgnoreQueryFilters()
                .Where(tenant => tenant.ShortUrl == normalized);
        }
    }

    /// <summary>
    /// Live tenant by public short URL for unauthenticated discovery (soft-deleted excluded).
    /// </summary>
    public sealed class LiveByShortUrlSpec : Specification<Tenant>, ISingleResultSpecification<Tenant>
    {
        public LiveByShortUrlSpec(string shortUrl)
        {
            var normalized = ShortUrl.Normalize(shortUrl);
            Query
                .IgnoreQueryFilters()
                .Where(tenant => tenant.ShortUrl == normalized && !tenant.IsDeleted);
        }
    }

    /// <summary>
    /// Loads a live tenant for platform-scoped edits.
    /// </summary>
    public sealed class ByIdSpec : Specification<Tenant>, ISingleResultSpecification<Tenant>
    {
        public ByIdSpec(long tenantId)
        {
            Query
                .IgnoreQueryFilters()
                .Where(tenant => tenant.Id == tenantId && !tenant.IsDeleted);
        }
    }

    /// <summary>
    /// Reads only the display name of a live tenant. It keeps the query filters: the tenant is the caller's own.
    /// </summary>
    internal sealed class NameByIdSpec : Specification<Tenant, string>, ISingleResultSpecification<Tenant, string>
    {
        public NameByIdSpec(long tenantId)
        {
            Query
                .AsNoTracking()
                .Where(tenant => tenant.Id == tenantId && !tenant.IsDeleted);
            Query.Select(tenant => tenant.Name);
        }
    }

    /// <summary>
    /// Loads settings for platform-scoped edits (tracked).
    /// </summary>
    public sealed class SettingsByTenantIdSpec : Specification<TenantSettings>, ISingleResultSpecification<TenantSettings>
    {
        public SettingsByTenantIdSpec(long tenantId)
        {
            Query
                .IgnoreQueryFilters()
                .Where(settings => settings.TenantId == tenantId);
        }
    }
}
