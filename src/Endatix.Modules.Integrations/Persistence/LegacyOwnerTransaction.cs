using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class LegacyOwnerTransaction(IntegrationsDbContext db, AppDbContext app, EndpointOwnerLock locks)
{
    internal Task<bool> UsesRowsAsync(CancellationToken ct) => db.Set<WebHookAuthority>().AnyAsync(ct);

    internal async Task<Result<T>> RunAsync<T>(EndpointOwner owner, Func<Task<Result<T>>> edit, CancellationToken ct)
    {
        try
        {
            if (app.Database.CurrentTransaction is not null)
            {
                // The outer command (for example a draft-review policy change) owns commit/rollback.
                return await JoinAsync(owner, edit, ct);
            }
            await using var tx = await app.Database.BeginTransactionAsync(ct);
            var result = await JoinAsync(owner, edit, ct);
            if (result.IsSuccess)
            {
                await tx.CommitAsync(ct);
            }
            return result;
        }
        catch (DbUpdateConcurrencyException) { return LegacyProjectionChange.Conflict(); }
        catch (TransactionLockTimeoutException) { return Result.Unavailable("Webhook settings are busy. Retry the request."); }
    }

    private async Task<Result<T>> JoinAsync<T>(EndpointOwner owner, Func<Task<Result<T>>> edit, CancellationToken ct)
    {
        await locks.AcquireAsync(app.Database, owner, ct);
        db.Database.SetDbConnection(app.Database.GetDbConnection());
        await db.Database.UseTransactionAsync(app.Database.CurrentTransaction!.GetDbTransaction(), ct);
        try
        {
            return await UsesRowsAsync(ct) ? await edit() : Result.Conflict("Webhook endpoint rows are not authoritative.");
        }
        finally
        {
            await db.Database.UseTransactionAsync(null, CancellationToken.None);
        }
    }
}
