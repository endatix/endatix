using System.Data.Common;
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
    public async Task ProvisionIfNewAsync(CancellationToken ct)
    {
        if (!options.Value.EnableAutoMigrations || await HasCoreStoreAsync(ct))
        {
            return;
        }
        await using var admin = AdministrativeConnection();
        await admin.OpenAsync(ct);
        await PrepareCatalogAsync(admin, ct);
    }

    private async Task PrepareCatalogAsync(DbConnection admin, CancellationToken ct)
    {
        var catalog = db.Database.GetDbConnection().Database;
        await TakeProvisioningLockAsync(admin, catalog, ct);
        if (await CatalogExistsAsync(admin, catalog, ct))
        {
            // Another initializer completed, or this is an existing empty installation.
            // Neither permits us to mint a new completion receipt.
            ClearFailedLogin();
            return;
        }
        await CreateCatalogAsync(admin, catalog, ct);
        ClearFailedLogin();
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync(ct);
        db.Set<WebHookAuthority>().Add(new());
        await db.SaveChangesAsync(ct);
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

    private async Task<bool> HasCoreStoreAsync(CancellationToken ct)
    {
        if (!await db.GetService<IRelationalDatabaseCreator>().ExistsAsync(ct))
        {
            return false;
        }
        var query = db.Database.IsNpgsql()
            ? """SELECT CASE WHEN to_regclass('"Forms"') IS NULL THEN 0 ELSE 1 END AS "Value" """
            : """SELECT CASE WHEN OBJECT_ID(N'Forms', N'U') IS NULL THEN 0 ELSE 1 END AS "Value" """;
        return await db.Database.SqlQueryRaw<int>(query).SingleAsync(ct) == 1;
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
