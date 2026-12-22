using System.Data.Common;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Endatix.IntegrationTests;

/// <summary>
/// The lock EF Core takes on a database while it migrates it, held by a session of the test's own: on PostgreSQL an
/// exclusive lock on the history table, on SQL Server the application lock <c>__EFMigrationsLock</c>.
/// </summary>
internal sealed class HeldMigrationLock : IAsyncDisposable
{
    private readonly DbConnection _holder;
    private readonly JobsTestDatabase _database;

    private HeldMigrationLock(DbConnection holder, JobsTestDatabase database)
    {
        _holder = holder;
        _database = database;
    }

    private bool IsPostgreSql => _database.Provider == TestDatabaseProvider.PostgreSql;

    public static async Task<HeldMigrationLock> TakeAsync(JobsTestDatabase database, CancellationToken cancellationToken)
    {
        var held = new HeldMigrationLock(
            database.Provider == TestDatabaseProvider.PostgreSql
                ? new NpgsqlConnection(database.ConnectionString)
                : new SqlConnection(database.ConnectionString),
            database);
        await held._holder.OpenAsync(cancellationToken);
        await using var take = held._holder.CreateCommand();
        take.CommandText = held.IsPostgreSql
            ? """
              CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);
              BEGIN;
              LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE;
              """
            : "EXEC sp_getapplock @Resource = N'__EFMigrationsLock', @LockMode = N'Exclusive', @LockOwner = N'Session'";
        await take.ExecuteNonQueryAsync(cancellationToken);
        return held;
    }

    /// <summary>Whether another session on the database is waiting for a lock.</summary>
    public async Task<bool> IsWaitedForAsync(CancellationToken cancellationToken) =>
        await _database.CountAsync(
            IsPostgreSql
                ? "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"
                : "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND wait_type LIKE 'LCK%'",
            cancellationToken) > 0;

    public ValueTask DisposeAsync() => _holder.DisposeAsync();
}
