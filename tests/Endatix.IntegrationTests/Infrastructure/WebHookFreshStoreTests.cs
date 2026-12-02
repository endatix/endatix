extern alias EndatixWebHost;

using System.Data.Common;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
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
    [InlineData(true, true, "Rows")]
    public async Task Startup_OnlyNewlyCreatedStoreWithJobsGetsAutomaticHandoff(bool jobs, bool precreate, string selected)
    {
        await WithCatalogAsync(async catalog =>
        {
            if (precreate)
            { await ExecuteAsync(catalog.Admin, $"CREATE DATABASE {catalog.Name}"); }
            await using var root = new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider);
            await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:JobsModule", jobs.ToString()));
            await VerifyNodeAsync(host.CreateClient, () => host.Services, selected);
        });
    }

    // I59: any applied Endatix migration makes the database an existing installation, even in a catalog the
    // operator created: it stays on the legacy sender until the fenced cutover.
    [Fact]
    public async Task Startup_CatalogWithAppliedMigrations_StaysLegacyWhenJobsTurnOn()
    {
        await WithCatalogAsync(async catalog =>
        {
            await ExecuteAsync(catalog.Admin, $"CREATE DATABASE {catalog.Name}");
            await using (var root = new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider))
            await using (var jobsOff = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:JobsModule", "false")))
            {
                await VerifyNodeAsync(jobsOff.CreateClient, () => jobsOff.Services, "Legacy");
            }
            await using var upgraded = new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider);
            await VerifyNodeAsync(upgraded.CreateClient, () => upgraded.Services, "Legacy");
        });
    }

    // Two nodes provision the same new catalog at once. Only their provisioning runs here: two hosts migrating
    // a brand-new catalog at the same moment race inside EF Core's own history-table creation, which is not
    // the webhook authority under test.
    [Fact]
    public async Task ProvisionIfNewAsync_TwoNodesAtOnce_MintOneMarkerAndTheNextNodeSelectsRows()
    {
        await WithCatalogAsync(async catalog =>
        {
            await using var first = WithoutHostedServices(new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider));
            await using var second = WithoutHostedServices(new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider));
            await Task.WhenAll(ProvisionAsync(first.Services), ProvisionAsync(second.Services));
            await using var root = new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider);
            await VerifyNodeAsync(root.CreateClient, () => root.Services, "Rows");
            await using var scope = root.Services.CreateAsyncScope();
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<WebHookAuthority>().CountAsync(Ct));
        });
    }

    // Two full nodes start on the same brand-new catalog. Both must select Rows: neither may read the store as
    // unmarked while the other is still creating it. Two hosts migrating a brand-new catalog at once can race inside
    // EF Core's own history-table creation (platform behavior, not webhook authority); a node that fails to start for
    // that reason is started again, as an orchestrator would.
    [Fact]
    public async Task Startup_TwoFullHostsOnABrandNewCatalog_BothSelectRows()
    {
        await WithCatalogAsync(async catalog =>
        {
            var nodes = await Task.WhenAll(StartNodeAsync(catalog), StartNodeAsync(catalog));
            try
            {
                foreach (var node in nodes)
                { await VerifyNodeAsync(node.CreateClient, () => node.Services, "Rows"); }
                await using var scope = nodes[0].Services.CreateAsyncScope();
                Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Set<WebHookAuthority>().CountAsync(Ct));
            }
            finally
            {
                foreach (var node in nodes)
                { await node.DisposeAsync(); }
            }
        });
    }

    private Task<EndatixWebApplicationFactory> StartNodeAsync(Catalog catalog) => Task.Run(async () =>
    {
        for (var attempt = 1; ; attempt++)
        {
            var node = new EndatixWebApplicationFactory(catalog.ConnectionString, fixture.Provider);
            try
            {
                _ = node.Services;
                return node;
            }
            catch (Exception error) when (attempt < 5 && error.ToString().Contains("qrtz_", StringComparison.OrdinalIgnoreCase))
            {
                await node.DisposeAsync();
                await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            }
        }
    }, Ct);

    private static WebApplicationFactory<EndatixWebHost::Program> WithoutHostedServices(EndatixWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.RemoveAll<IHostedService>()));

    private static Task ProvisionAsync(IServiceProvider services) => Task.Run(async () =>
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWebHookStoreProvisioner>().ProvisionIfNewAsync(Ct);
    }, Ct);

    private sealed record Catalog(string Name, string ConnectionString, DbConnection Admin);

    private async Task WithCatalogAsync(Func<Catalog, Task> test)
    {
        var name = "webhook_fixture_" + Guid.NewGuid().ToString("N");
        var pg = fixture.Provider == TestDatabaseProvider.PostgreSql;
        var connection = pg ? new NpgsqlConnectionStringBuilder(fixture.ServerConnectionString) { Database = name }.ConnectionString
            : new SqlConnectionStringBuilder(fixture.ServerConnectionString) { InitialCatalog = name }.ConnectionString;
        await using DbConnection admin = pg ? new NpgsqlConnection(fixture.ServerConnectionString) : new SqlConnection(fixture.ServerConnectionString);
        await admin.OpenAsync(Ct);
        try
        {
            await test(new(name, connection, admin));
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
        var selection = scope.ServiceProvider.GetRequiredService<WebHookDeliverySelection>();
        // A node that found no authority table yet binds once its migrations (or a peer's) create it.
        Assert.True(await JobsTestWait.UntilAsync(() => Task.FromResult(selection.Sender != WebHookSender.Unknown), TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(selected, selection.Sender.ToString());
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
