using System.Data.Common;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Lane", "Jobs")]
public sealed class WebHookFreshStoreTests(DbIntegrationFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, false, "Rows")]
    [InlineData(false, false, "Legacy")]
    [InlineData(true, true, "Legacy")]
    public async Task Startup_OnlyNewlyCreatedStoreWithJobsGetsAutomaticHandoff(bool jobs, bool precreate, string selected)
    {
        var name = "webhook_fixture_" + Guid.NewGuid().ToString("N");
        var pg = fixture.Provider == TestDatabaseProvider.PostgreSql;
        var catalog = pg ? new NpgsqlConnectionStringBuilder(fixture.ServerConnectionString) { Database = name }.ConnectionString
            : new SqlConnectionStringBuilder(fixture.ServerConnectionString) { InitialCatalog = name }.ConnectionString;
        await using DbConnection admin = pg ? new NpgsqlConnection(fixture.ServerConnectionString) : new SqlConnection(fixture.ServerConnectionString);
        await admin.OpenAsync(Ct);
        try
        {
            if (precreate)
            { await ExecuteAsync(admin, $"CREATE DATABASE {name}"); }
            await using var root = new EndatixWebApplicationFactory(catalog, fixture.Provider);
            await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:JobsModule", jobs.ToString()));
            var first = Task.Run(() => VerifyNodeAsync(host.CreateClient, () => host.Services, selected), Ct);
            if (jobs && !precreate)
            {
                await using var peer = new EndatixWebApplicationFactory(catalog, fixture.Provider);
                await Task.WhenAll(first, Task.Run(() => VerifyNodeAsync(peer.CreateClient, () => peer.Services, selected), Ct));
            }
            else
            { await first; }
        }
        finally
        {
            await ExecuteAsync(admin, pg ? $"DROP DATABASE IF EXISTS {name} WITH (FORCE)" :
                $"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END");
        }
    }

    private static async Task VerifyNodeAsync(Func<HttpClient> create, Func<IServiceProvider> provider, string selected)
    {
        using var client = create();
        using var response = await client.GetAsync("/health", Ct);
        response.EnsureSuccessStatusCode();
        await using var scope = provider().CreateAsyncScope();
        Assert.Equal(selected, scope.ServiceProvider.GetRequiredService<WebHookDeliverySelection>().Sender.ToString());
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        Assert.Equal(selected == "Rows", await db.Set<WebHookAuthority>().AnyAsync(Ct));
    }

    private static async Task ExecuteAsync(DbConnection admin, string sql)
    {
        await using var command = admin.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }
}
