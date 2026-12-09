using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Provisioning;

/// <inheritdoc />
internal sealed class ExternalAccountLock(AppIdentityDbContext identityDbContext) : IExternalAccountLock
{
    /// <inheritdoc />
    public async Task<bool> IsDeactivatedAsync(
        long tenantId, string authProvider, string externalSubjectId, CancellationToken cancellationToken)
    {
        var lockoutEnd = await identityDbContext.Users
            .AsNoTracking()
            .Where(user => user.TenantId == tenantId
                && user.AuthProvider == authProvider
                && user.ExternalSubjectId == externalSubjectId)
            .Select(user => user.LockoutEnd)
            .FirstOrDefaultAsync(cancellationToken);
        return AccountLock.IsDeactivated(lockoutEnd);
    }
}
