using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.IntegrationTests;

// Write fixtures as the old binary did: only columns present before webhook signing.
internal sealed class HistoricalWebHookRows(AppDbContext db, long tenantId)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal Task InsertTenantAsync() => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "Tenants" ("Id", "Name", "ShortUrl", "CreatedAt", "IsDeleted")
        VALUES ({tenantId}, 'webhook-migration', 'tnntwk91', {DateTime.UnixEpoch}, {false})
        """, Ct);

    internal Task InsertSettingsAsync(string settings) => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "TenantSettings" ("TenantId", "WebHookSettingsJson")
        VALUES ({tenantId}, CAST({settings} AS json))
        """, Ct);

    internal Task InsertFormAsync(long id, string name, string? settings) => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "Forms" ("Id", "TenantId", "Name", "IsEnabled", "IsPublic", "CreatedAt", "IsDeleted", "WebHookSettingsJson")
        VALUES ({id}, {tenantId}, {name}, {false}, {true}, {DateTime.UnixEpoch}, {false}, CAST({settings} AS json))
        """, Ct);
}
