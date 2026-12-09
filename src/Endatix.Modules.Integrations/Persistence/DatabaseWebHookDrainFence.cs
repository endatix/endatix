using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class DatabaseWebHookDrainFence(IntegrationsDbContext db) : IWebHookDrainFence
{
    public async Task<bool> IsFullyDrainedAsync(CancellationToken ct)
    {
        // An empty queue is meaningless while another connection can insert, claim
        // or acknowledge work. Keep this maintenance connection open through commit.
        var fence = db.Database.IsNpgsql() ? POSTGRESQL_ADMISSION : SQL_SERVER_ADMISSION;
        return await ReadAsync(fence, ct) == 1 && await ReadAsync(OUTSTANDING_WORK, ct) == 0;
    }

    private Task<int> ReadAsync(string query, CancellationToken ct) => db.Database.SqlQueryRaw<int>(query).SingleAsync(ct);

    private const string POSTGRESQL_ADMISSION = """
        SELECT CASE WHEN NOT d.datallowconn AND NOT EXISTS
            (SELECT 1 FROM pg_stat_activity s WHERE s.datid = d.oid AND s.pid <> pg_backend_pid())
            THEN 1 ELSE 0 END AS "Value"
        FROM pg_database d WHERE d.datname = current_database()
        """;

    private const string SQL_SERVER_ADMISSION = """
        SELECT CASE WHEN DATABASEPROPERTYEX(DB_NAME(), 'UserAccess') = 'SINGLE_USER'
            THEN 1 ELSE 0 END AS "Value"
        """;

    private const string OUTSTANDING_WORK = """
        SELECT CASE WHEN EXISTS (SELECT 1 FROM "OutboxMessages" WHERE "Status" <> 1 OR "LockedUntil" IS NOT NULL)
            OR EXISTS (SELECT 1 FROM jobs."BackgroundJobs" WHERE "JobType" = 'WebHookDelivery' AND "Status" IN (0,1,2))
            THEN 1 ELSE 0 END AS "Value"
        """;
}
