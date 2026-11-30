using System.Globalization;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class EndpointOwnerLock(ITransactionLock locks)
{
    public Task<IDbContextTransaction> BeginAsync(IntegrationsDbContext db, EndpointOwner owner, CancellationToken ct)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{owner.TenantId}:{owner.FormId}");
        var request = new TransactionLockRequest(TransactionLockScopes.WEBHOOK_ENDPOINT_BACKFILL, key) { Timeout = TimeSpan.FromSeconds(15) };
        return locks.BeginLockedTransactionAsync(db.Database, request, ct);
    }
}
