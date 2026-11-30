using System.Globalization;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class EndpointOwnerLock(ITransactionLock locks)
{
    private static readonly TransactionLockRequest _authority = new(TransactionLockScopes.WEBHOOK_ENDPOINT_BACKFILL, "authority")
    { Timeout = TimeSpan.FromSeconds(15) };

    internal Task<IDbContextTransaction> BeginCutoverAsync(IntegrationsDbContext db, CancellationToken ct) =>
        locks.BeginLockedTransactionAsync(db.Database, _authority, ct);

    public async Task<IDbContextTransaction> BeginAsync(IntegrationsDbContext db, EndpointOwner owner, CancellationToken ct)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{owner.TenantId}:{owner.FormId}");
        var request = new TransactionLockRequest(TransactionLockScopes.WEBHOOK_ENDPOINT_BACKFILL, key) { Timeout = TimeSpan.FromSeconds(15) };
        var tx = await locks.BeginLockedTransactionAsync(db.Database, _authority with { Mode = TransactionLockMode.Shared }, ct);
        try
        {
            await locks.AcquireAsync(db.Database, request, ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }
}
