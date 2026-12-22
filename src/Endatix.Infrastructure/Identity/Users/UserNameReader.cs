using Endatix.Core.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Users;

internal sealed class UserNameReader(AppIdentityDbContext identity) : IUserNameReader
{
    // Removing a user's access clears their tenant, so the tenant filter leaves them out too.
    public async Task<string?> FindNameAsync(long tenantId, long userId, CancellationToken cancellationToken)
    {
        var user = await identity.Users.AsNoTracking()
            .Where(user => user.Id == userId && user.TenantId == tenantId)
            .Select(user => new { user.DisplayName, user.Email })
            .SingleOrDefaultAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(user?.DisplayName) ? user?.Email : user.DisplayName;
    }
}
