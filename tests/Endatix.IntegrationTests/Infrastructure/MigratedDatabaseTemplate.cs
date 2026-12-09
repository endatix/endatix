using System.Data.Common;
using System.Runtime.CompilerServices;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace Endatix.IntegrationTests;

/// <summary>
/// Every fixture database of this assembly starts with every module's migrations applied: the template is built by a
/// host with every module on, Reporting included, which the shared host leaves off.
/// </summary>
internal static class MigratedDatabaseTemplate
{
    [ModuleInitializer]
    internal static void Register() => IntegrationDatabaseTemplate.Use(MigrateAsync);

    // Starting the host applies the migrations; its background work stays off, so it leaves no scheduler or outbox rows.
    // The template stands for an existing installation: starting on its empty catalog marks it fresh for row webhook
    // delivery (I59), so the marker is removed again. Tests that need a marked store mark it themselves (cutover or a
    // fresh catalog).
    internal static async Task MigrateAsync(string connectionString, TestDatabaseProvider provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using (var factory = new EndatixWebApplicationFactory(connectionString, provider)
            .WithWebHostBuilder(builder => builder.UseSetting("Endatix:FeatureFlags:ReportingModule", "true")))
        {
            _ = factory.Services;
        }
        await using DbConnection connection = provider == TestDatabaseProvider.PostgreSql
            ? new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString)
            : new SqlConnection(new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var unmark = connection.CreateCommand();
        unmark.CommandText = """DELETE FROM integrations."WebHookAuthority" """;
        await unmark.ExecuteNonQueryAsync(cancellationToken);
    }
}
