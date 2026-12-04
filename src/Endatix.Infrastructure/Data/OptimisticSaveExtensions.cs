using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Saves guarded by concurrency tokens, for writers that race a background run or a sweep over the same rows: the
/// writer that comes second keeps out of the way instead of failing.
/// </summary>
[Experimental("ENDATIX0007")]
public static class OptimisticSaveExtensions
{
    /// <summary>
    /// Saves, unless another writer moved a row first; false when one did. The save stops at the first row that moved,
    /// which is detached; any other pending change stays tracked and is saved by the next save of this context, so a
    /// caller that wants none of it clears the change tracker. A conflict that names no row is rethrown, since
    /// detaching nothing would leave the failing change tracked.
    /// </summary>
    public static async Task<bool> SaveUnlessMovedAsync(this DbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException moved) when (moved.Entries.Count > 0)
        {
            Detach(moved.Entries);
            return false;
        }
    }

    /// <summary>
    /// Saves every change, dropping the ones whose row another writer moved first: the other writer's state wins for
    /// those rows, and the rest still save. A conflict that names no row is rethrown, since dropping nothing would
    /// only fail again.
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
            catch (DbUpdateConcurrencyException moved) when (moved.Entries.Count > 0)
            {
                Detach(moved.Entries);
            }
        }
    }

    private static void Detach(IEnumerable<EntityEntry> entries)
    {
        foreach (var entry in entries)
        {
            entry.State = EntityState.Detached;
        }
    }
}
