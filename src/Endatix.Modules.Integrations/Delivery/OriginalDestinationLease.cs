using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class OriginalDestinationLease(IntegrationsDbContext db, AppDbContext app, EndpointOwnerLock locks)
{
    internal async Task<T> RunAsync<T>(WebHookDestination target, Func<Task<T>> work, CancellationToken ct)
    {
        var owner = new EndpointOwner(target.Lookup.TenantId, target.OwnerFormId);
        await using var tx = await locks.BeginAsync(db, owner, ct);
        if (owner.FormId is null && target.Lookup.FormId is { } form)
        {
            // A tenant binding also depends on the event form continuing to inherit.
            // Always take the tenant lock before the form lock.
            await locks.AlsoLockFormAsync(db.Database, new(owner.TenantId, form), ct);
        }
        app.Database.SetDbConnection(db.Database.GetDbConnection());
        await app.Database.UseTransactionAsync(tx.GetDbTransaction(), ct);
        try
        {
            var result = await work();
            await tx.CommitAsync(ct);
            return result;
        }
        finally { await app.Database.UseTransactionAsync(null, CancellationToken.None); }
    }
}
