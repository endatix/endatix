using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Infrastructure.Data.Repositories;

internal static class SqlServerReadLockTimeout
{
    // After reserving the parent, never wait on a writer that already owns a
    // definition or draft: that writer might need our parent key to finish.
    internal static async Task<T> WithoutWaitingAsync<T>(AppDbContext db, Func<Task<T>> read, CancellationToken ct)
    {
        var previous = await db.Database.SqlQuery<int>($"SELECT @@LOCK_TIMEOUT AS Value").SingleAsync(ct);
        try
        {
            await SetAsync(db, 0, ct);
            return await read();
        }
        finally
        {
            await SetAsync(db, previous, CancellationToken.None);
        }
    }

    private static async Task SetAsync(AppDbContext db, int milliseconds, CancellationToken ct)
    {
        // A parameterized sp_executesql would restore the old setting immediately.
        // Both values are integers; restore even when the caller cancelled the read.
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
#pragma warning disable S2077 // A parameterized RPC scopes SET to that RPC; only a provider-returned Int32 or zero enters this session batch.
        command.CommandText = "SET LOCK_TIMEOUT " + milliseconds.ToString(CultureInfo.InvariantCulture);
#pragma warning restore S2077
        await command.ExecuteNonQueryAsync(ct);
    }
}
