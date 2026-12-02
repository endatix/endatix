using System.Data.Common;
using Npgsql;

namespace Endatix.Modules.Integrations.Persistence;

/// <summary>Whether any Endatix migration has been applied to a database, in any module's history table.</summary>
internal static class EndatixMigrationHistory
{
    private const string HISTORY_TABLE = "__EFMigrationsHistory";

    internal static async Task<bool> AnyAppliedAsync(DbConnection connection, CancellationToken ct)
    {
        var postgres = connection is NpgsqlConnection;
        foreach (var schema in await SchemasAsync(connection, postgres, ct))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = postgres
                ? $"SELECT CASE WHEN EXISTS (SELECT 1 FROM \"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".\"{HISTORY_TABLE}\") THEN 1 ELSE 0 END"
                : $"SELECT CASE WHEN EXISTS (SELECT 1 FROM [{schema.Replace("]", "]]", StringComparison.Ordinal)}].[{HISTORY_TABLE}]) THEN 1 ELSE 0 END";
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) == 1)
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<List<string>> SchemasAsync(DbConnection connection, bool postgres, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = postgres
            ? $"SELECT table_schema FROM information_schema.tables WHERE table_name = '{HISTORY_TABLE}' AND table_schema NOT IN ('pg_catalog', 'information_schema')"
            : $"SELECT s.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE t.name = '{HISTORY_TABLE}'";
        var schemas = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            schemas.Add(reader.GetString(0));
        }
        return schemas;
    }
}

/// <summary>A session lock in the target catalog that serializes fresh-store provisioning across nodes.</summary>
internal sealed class CatalogLock : IAsyncDisposable
{
    private const string RESOURCE = "Endatix.WebHooks.Provision";
    private readonly DbConnection _connection;

    private CatalogLock(DbConnection connection) => _connection = connection;

    internal static async Task<CatalogLock> TakeAsync(DbConnection connection, CancellationToken ct)
    {
        await ExecuteAsync(connection, connection is NpgsqlConnection
            ? $"SELECT pg_advisory_lock(hashtextextended('{RESOURCE}', 0))"
            : $"""
              DECLARE @r int; EXEC @r=sp_getapplock @Resource='{RESOURCE}',@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=60000;
              IF @r<0 THROW 50000,'Webhook database provisioning is busy.',1;
              """, ct);
        return new CatalogLock(connection);
    }

    public async ValueTask DisposeAsync() => await ExecuteAsync(_connection, _connection is NpgsqlConnection
        ? $"SELECT pg_advisory_unlock(hashtextextended('{RESOURCE}', 0))"
        : $"EXEC sp_releaseapplock @Resource='{RESOURCE}',@LockOwner='Session'", CancellationToken.None);

    private static async Task ExecuteAsync(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
