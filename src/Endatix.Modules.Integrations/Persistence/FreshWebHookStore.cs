using System.Data.Common;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations.Operations;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class FreshWebHookStore(IntegrationsDbContext db, IOptions<DataOptions> options) : IWebHookStoreProvisioner
{
    // SQL Server scripts separate batches with GO lines; PostgreSQL scripts have none.
    private static readonly Regex _batchSeparator = new(@"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    // I59: a database is fresh when no Endatix migration has been applied to it, whether or not its catalog existed.
    // Only an absent catalog needs a server-level connection (to create it); the fresh check and the marker run in
    // the catalog itself, under a lock every starting node takes, before any node reads the marker.
    public async Task ProvisionIfNewAsync(CancellationToken ct)
    {
        if (!options.Value.EnableAutoMigrations)
        {
            return;
        }
        await EnsureCatalogAsync(ct);
        await MarkIfFreshAsync(ct);
    }

    private async Task EnsureCatalogAsync(CancellationToken ct)
    {
        if (await db.GetService<IRelationalDatabaseCreator>().ExistsAsync(ct))
        {
            return;
        }
        await using var admin = AdministrativeConnection();
        await admin.OpenAsync(ct);
        await PrepareCatalogAsync(admin, ct);
    }

    private async Task MarkIfFreshAsync(CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = db.Database.GetDbConnection();
            await using var held = await CatalogLock.TakeAsync(connection, ct);
            if (!await EndatixMigrationHistory.AnyAppliedAsync(connection, ct))
            {
                await MigrateMarkedAsync(ct);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task PrepareCatalogAsync(DbConnection admin, CancellationToken ct)
    {
        var catalog = db.Database.GetDbConnection().Database;
        await TakeProvisioningLockAsync(admin, catalog, ct);
        if (!await CatalogExistsAsync(admin, catalog, ct))
        {
            await CreateCatalogAsync(admin, catalog, ct);
        }
        ClearFailedLogin();
    }

    // The authority table and its marker commit together, so a node reads either no table (and waits) or a marked
    // store, never an empty table that would mean "unmarked".
    private async Task MigrateMarkedAsync(CancellationToken ct)
    {
        var script = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.NoTransactions);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var batch in _batchSeparator.Split(script).Where(b => !string.IsNullOrWhiteSpace(b)))
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync(ct);
        }
        db.Set<WebHookAuthority>().Add(new());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private void ClearFailedLogin()
    {
        if (db.Database.GetDbConnection() is SqlConnection target)
        { SqlConnection.ClearPool(target); }
    }

    private static async Task<bool> CatalogExistsAsync(DbConnection admin, string catalog, CancellationToken ct)
    {
        await using var cmd = admin.CreateCommand();
        cmd.CommandText = admin is NpgsqlConnection
            ? "SELECT COUNT(*) FROM pg_database WHERE datname=@name"
            : "SELECT COUNT(*) FROM sys.databases WHERE name=@name";
        var name = cmd.CreateParameter();
        name.ParameterName = "name";
        name.Value = catalog;
        cmd.Parameters.Add(name);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    private DbConnection AdministrativeConnection() => db.Database.IsNpgsql()
        ? new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()) { Database = "postgres", Pooling = false }.ConnectionString)
        : new SqlConnection(new SqlConnectionStringBuilder(db.Database.GetConnectionString()) { InitialCatalog = "master", Pooling = false }.ConnectionString);

    private static async Task TakeProvisioningLockAsync(DbConnection admin, string catalog, CancellationToken ct)
    {
        await using var cmd = admin.CreateCommand();
        cmd.CommandText = admin is NpgsqlConnection
            ? "SELECT pg_advisory_lock(hashtextextended(@resource, 0))"
            : """
              DECLARE @r int; EXEC @r=sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=30000;
              IF @r<0 THROW 50000,'Webhook database provisioning is busy.',1;
              """;
        var resource = cmd.CreateParameter();
        resource.ParameterName = "resource";
        resource.Value = "Endatix.WebHooks.Provision:" + catalog;
        cmd.Parameters.Add(resource);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task CreateCatalogAsync(DbConnection admin, string catalog, CancellationToken ct)
    {
        MigrationOperation create = admin is NpgsqlConnection ? new NpgsqlCreateDatabaseOperation { Name = catalog }
            : new SqlServerCreateDatabaseOperation { Name = catalog, FileName = new SqlConnectionStringBuilder(db.Database.GetConnectionString()).AttachDBFilename };
        // Use the provider's quoting and creation defaults, but never swallow an
        // already-exists race: only the successful CREATE proves fresh provenance.
        foreach (var operation in db.GetService<IMigrationsSqlGenerator>().Generate([create]))
        {
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = operation.CommandText;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
