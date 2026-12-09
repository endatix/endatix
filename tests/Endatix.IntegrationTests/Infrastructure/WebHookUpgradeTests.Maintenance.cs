using System.Data.Common;
using Endatix.Core.Entities;
using Endatix.Hosting;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookUpgradeTests
{
    private static string Unpooled(DatabaseInfrastructureFixture db) => db.Provider == TestDatabaseProvider.PostgreSql
        ? new NpgsqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString
        : new SqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString;
    // The content root the test hosts use (WebApplicationFactory resolves it from the solution): Data Protection keys
    // its protectors to it, so the maintenance host must match to read endpoint secrets. Found from the test assembly,
    // since CI's deterministic build has no source file paths (/_/...).
    private static string HostDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Endatix.slnx")))
            {
                return Path.Combine(dir.FullName, "src", "Endatix.WebHost");
            }
        }
        throw new DirectoryNotFoundException("Endatix.slnx was not found above the test assembly.");
    }

    private static async Task CompleteOfflineAsync(DatabaseInfrastructureFixture database, bool expected = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = HostDirectory(), EnvironmentName = "Staging" });
        var pg = database.Provider == TestDatabaseProvider.PostgreSql;
        builder.Configuration["ConnectionStrings:DefaultConnection"] = pg
            ? new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = false, ApplicationName = "webhook-maintenance" }.ConnectionString
            : new SqlConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ConnectionString;
        builder.Configuration["ConnectionStrings:DefaultConnection_DbProvider"] = database.Provider.ToString();
        var auth = IntegrationTestAuthSettings.FromEnvironment();
        builder.Configuration["Endatix:Auth:Providers:EndatixJwt:SigningKey"] = auth.SigningKey;
        builder.Configuration["Endatix:Submissions:AccessTokenSigningKey"] = auth.SigningKey;
        builder.Host.ConfigureEndatix();
        await using var maintenance = builder.Build();
        await using DbConnection master = pg ? new NpgsqlConnection(database.ServerConnectionString) : new SqlConnection(database.ServerConnectionString);
        await master.OpenAsync(Ct);
        var name = pg ? new NpgsqlConnectionStringBuilder(database.ConnectionString).Database! :
            new SqlConnectionStringBuilder(database.ConnectionString).InitialCatalog;
        Assert.Matches("^[a-zA-Z0-9_]+$", name);
        try
        {
            Assert.Equal(expected, await IntegrationsModule.CompleteWebhookCutoverAsync(maintenance.Services,
                connection => pg ? FencePostgresAsync(master, name) : ExecuteAsync(connection, "ALTER DATABASE CURRENT SET SINGLE_USER WITH NO_WAIT"), Ct));
        }
        finally
        {
            await ExecuteAsync(master, pg ? $"ALTER DATABASE \"{name}\" ALLOW_CONNECTIONS true" : $"ALTER DATABASE [{name}] SET MULTI_USER");
        }
    }

    private static async Task FencePostgresAsync(DbConnection master, string name)
    {
        await ExecuteAsync(master, $"ALTER DATABASE \"{name}\" ALLOW_CONNECTIONS false");
        await ExecuteAsync(master, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname='{name}' AND application_name <> 'webhook-maintenance' AND state='idle'");
    }

    private static async Task ExecuteAsync(DbConnection connection, string text)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task AssertIncompatibleAsync(DatabaseInfrastructureFixture database, Identity identity, bool queued)
    {
        var pending = await LeavePendingAsync(database, identity, queued);
        await using DbConnection connection = database.Provider == TestDatabaseProvider.PostgreSql
            ? new NpgsqlConnection(Unpooled(database)) : new SqlConnection(Unpooled(database));
        await connection.OpenAsync(Ct);
        await using var root = Factory(database);
        await using var incompatible = root.WithWebHostBuilder(b =>
        {
            Configure(b, queued);
            b.UseSetting("Endatix:FeatureFlags:JobsModule", "false");
        });
        var error = Assert.Throws<InvalidOperationException>(() => incompatible.CreateClient());
        Assert.Contains("Legacy delivery cannot start", error.Message, StringComparison.Ordinal);
        await using var query = connection.CreateCommand();
        query.CommandText = """SELECT COUNT(*) FROM "OutboxMessages" WHERE "Id"=@id AND "Status"=0 AND "Attempts"=0 AND "LockedBy" IS NULL""";
        var id = query.CreateParameter();
        id.ParameterName = "id";
        id.Value = pending;
        query.Parameters.Add(id);
        Assert.Equal(1, Convert.ToInt32(await query.ExecuteScalarAsync(Ct)));
    }

    private static async Task<long> LeavePendingAsync(DatabaseInfrastructureFixture database, Identity identity, bool queued)
    {
        await using var root = Factory(database);
        await using var ready = root.WithWebHostBuilder(b => Configure(b, queued));
        using var client = ready.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        await CreateFormAsync(client, "pending on restart");
        using var scope = ready.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages
            .Where(m => m.EventType == "form.created" && m.Status == OutboxMessageStatus.Pending)
            .Select(m => m.Id).SingleAsync(Ct);
    }
}
