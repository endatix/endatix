using System.Globalization;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
        var tx = await locks.BeginLockedTransactionAsync(db.Database, _authority with { Mode = TransactionLockMode.Shared }, ct);
        try
        {
            await locks.AcquireAsync(db.Database, Request(owner), ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    internal async Task AcquireAsync(DatabaseFacade database, EndpointOwner owner, CancellationToken ct)
    {
        await locks.AcquireAsync(database, _authority with { Mode = TransactionLockMode.Shared }, ct);
        await locks.AcquireAsync(database, Request(owner), ct);
    }

    internal Task AlsoLockFormAsync(DatabaseFacade database, EndpointOwner form, CancellationToken ct) =>
        locks.AcquireAsync(database, Request(form), ct);

    private static TransactionLockRequest Request(EndpointOwner owner) => new(TransactionLockScopes.WEBHOOK_ENDPOINT_BACKFILL,
        string.Create(CultureInfo.InvariantCulture, $"{owner.TenantId}:{owner.FormId}"))
    { Timeout = TimeSpan.FromSeconds(15) };
}
