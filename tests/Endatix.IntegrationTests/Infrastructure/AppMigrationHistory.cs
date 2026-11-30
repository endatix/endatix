using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.IntegrationTests;

// Both contexts share history. A targeted app migration must leave every unrelated row alone.
internal sealed class AppMigrationHistory(AppDbContext db, string[] before)
{
    internal static async Task<AppMigrationHistory> CaptureAsync(AppDbContext db, CancellationToken ct) =>
        new(db, (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray());

    internal async Task AssertUnchangedAsync(CancellationToken ct) =>
        Assert.Equal(before, await db.Database.GetAppliedMigrationsAsync(ct));

    internal async Task AssertAtAsync(string target, CancellationToken ct)
    {
        var app = db.Database.GetMigrations().ToArray();
        Assert.Contains(target, app);
        var expected = before.Except(app).Concat(app.TakeWhile(id => id != target)).Append(target);
        Assert.Equal(expected.Order(StringComparer.Ordinal), await db.Database.GetAppliedMigrationsAsync(ct));
    }
}
