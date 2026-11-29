using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

public class TenantSettingsByTenantIdSpec : Specification<TenantSettings>
{
    /// <summary>Reads a detached snapshot of one tenant's settings.</summary>
    public TenantSettingsByTenantIdSpec(long tenantId) : this(tenantId, false) { }

    internal static TenantSettingsByTenantIdSpec ForUpdate(long tenantId) => new(tenantId, true);

    private TenantSettingsByTenantIdSpec(long tenantId, bool track)
    {
        Query.Where(ts => ts.TenantId == tenantId);
        if (track)
        {
            Query.AsTracking();
        }
        else
        {
            Query.AsNoTracking();
        }
    }
}
