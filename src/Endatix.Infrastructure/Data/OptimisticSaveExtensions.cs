using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Saves guarded by concurrency tokens, for writers that race a background run or a sweep over the same rows: the
/// writer that comes second keeps out of the way instead of failing.
/// </summary>
public static class OptimisticSaveExtensions
{
    /// <summary>
    /// Saves, unless another writer moved a row first; false when one did. The rows that moved are detached, so the
    /// context can be used again, and nothing of this save is kept.
    /// </summary>
    public static async Task<bool> SaveUnlessMovedAsync(this DbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException moved)
        {
            Detach(moved.Entries);
            return false;
        }
    }

    /// <summary>
    /// Saves every change, dropping the ones whose row another writer moved first: the other writer's state wins for
    /// those rows, and the rest still save.
    /// </summary>
    public static async Task SaveSkippingMovedAsync(this DbContext db, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException moved)
            {
                Detach(moved.Entries);
            }
        }
    }

    private static void Detach(IEnumerable<EntityEntry> entries)
    {
        foreach (EntityEntry entry in entries)
        {
            entry.State = EntityState.Detached;
        }
    }
}
