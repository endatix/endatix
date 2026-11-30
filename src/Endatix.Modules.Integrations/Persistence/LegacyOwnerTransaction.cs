using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class LegacyOwnerTransaction(IntegrationsDbContext db, AppDbContext app, EndpointOwnerLock locks)
{
    internal async Task<Result> RunAsync(EndpointOwner owner, Func<Task<Result>> edit, CancellationToken ct)
    {
        await using var tx = await locks.BeginAsync(db, owner, ct);
        if (!await db.Set<WebHookAuthority>().AnyAsync(ct))
        {
            return Result.Conflict("Webhook endpoint rows are not yet authoritative.");
        }
        app.Database.SetDbConnection(db.Database.GetDbConnection());
        await app.Database.UseTransactionAsync(tx.GetDbTransaction(), ct);
        try
        {
            return await CommitEditAsync(edit, tx, ct);
        }
        finally
        {
            await app.Database.UseTransactionAsync(null, CancellationToken.None);
        }
    }

    private static async Task<Result> CommitEditAsync(Func<Task<Result>> edit, IDbContextTransaction tx, CancellationToken ct)
    {
        try
        {
            var result = await edit();
            if (result.IsSuccess)
            {
                await tx.CommitAsync(ct);
            }
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            return LegacyProjectionChange.Conflict();
        }
    }
}
