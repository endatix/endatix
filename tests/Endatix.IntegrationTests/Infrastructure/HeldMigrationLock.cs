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
        if (held.IsPostgreSql)
        {
            // Committed on its own, or the host would wait for the table's creation instead of the lock.
            await database.ExecuteAsync(
                """CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL)""",
                cancellationToken);
        }

        await using var take = held._holder.CreateCommand();
        take.CommandText = held.IsPostgreSql
            ? """BEGIN; LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE;"""
            : "EXEC sp_getapplock @Resource = N'__EFMigrationsLock', @LockMode = N'Exclusive', @LockOwner = N'Session'";
        await take.ExecuteNonQueryAsync(cancellationToken);
        return held;
    }

    /// <summary>Whether another session is waiting for this lock.</summary>
    public async Task<bool> IsWaitedForAsync(CancellationToken cancellationToken) =>
        await _database.CountAsync(
            IsPostgreSql
                ? """SELECT COUNT(*) FROM pg_locks WHERE NOT granted AND relation = '"__EFMigrationsHistory"'::regclass"""
                : """
                  SELECT COUNT(*) FROM sys.dm_tran_locks
                  WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT'
                    AND resource_database_id = DB_ID() AND CHARINDEX('__EFMigrationsLock', resource_description) > 0
                  """,
            cancellationToken) > 0;

    public ValueTask DisposeAsync() => _holder.DisposeAsync();
}
