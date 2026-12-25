extern alias EndatixWebHost;

using System.Data.Common;
using System.Globalization;
using System.Net;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Persistence;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Hosts of one deployment that start together on an empty database. EF Core's migration lock covers the whole chain on
/// SQL Server but only one migration at a time on PostgreSQL, so there a host can fail on a migration another one applied
/// first and stop; its restart must then find the finished schema.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
[Trait("Lane", "Jobs")]
public sealed class StartupMigrationConcurrencyTests(DbIntegrationFixture fixture)
{
    private const int HOSTS = 3;

    [Fact]
    public async Task Hosts_started_together_are_ready_at_the_latest_after_a_restart_and_apply_each_migration_once()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        var hosts = Enumerable.Range(1, HOSTS).Select(workerId => EveryModuleOn(factory, workerId)).ToList();

        // Act
        var starts = await Task.WhenAll(hosts.Select(host => Task.Run(() => StartAsync(host, ct), ct)));
        List<HostStart> restarts = [];
        for (var i = 0; i < HOSTS; i++)
        {
            if (starts[i].Failure is not null)
            {
                restarts.Add(await StartAsync(EveryModuleOn(factory, workerId: i + 1), ct));
            }
        }

        // Assert
        var failures = starts.Select(start => start.Failure).OfType<Exception>().ToList();
        failures.Should().AllBeAssignableTo<DbException>("only a migration another host applied first may stop a host");
        if (database.Provider == TestDatabaseProvider.SqlServer)
        {
            failures.Should().BeEmpty("SQL Server holds the migration lock over the whole chain");
        }

        var running = starts.Where(start => start.Failure is null).Concat(restarts).ToList();
        running.Should().HaveCount(HOSTS).And.OnlyContain(start => start.Ready == HttpStatusCode.OK);
        await ShouldListEachMigrationOnceAsync(running[0].Services!, ct);
    }

    // The base factory disposes the hosts derived from it.
    private static WebApplicationFactory<EndatixWebHost::Program> EveryModuleOn(EndatixWebApplicationFactory factory, int workerId) =>
        factory.WithWebHostBuilder(builder => builder
            .UseSetting("Endatix:Data:SnowflakeWorkerId", workerId.ToString(CultureInfo.InvariantCulture))
            .UseSetting("Endatix:FeatureFlags:ReportingModule", "true"));

    private static async Task<HostStart> StartAsync(
        WebApplicationFactory<EndatixWebHost::Program> host,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = host.CreateClient();
            using var response = await client.GetAsync(new Uri("/ready", UriKind.Relative), cancellationToken);
            return new HostStart(host.Services, response.StatusCode, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HostStart(null, null, ex);
        }
    }

    private static async Task ShouldListEachMigrationOnceAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database;
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Database;
        (await app.GetAppliedMigrationsAsync(cancellationToken)).Should().BeEquivalentTo(
            app.GetMigrations().Concat(identity.GetMigrations()),
            "the core contexts share one history table");

        foreach (var module in ModuleContexts(scope.ServiceProvider))
        {
            (await module.Database.GetAppliedMigrationsAsync(cancellationToken))
                .Should().BeEquivalentTo(module.Database.GetMigrations(), module.GetType().Name);
        }
    }

    private static DbContext[] ModuleContexts(IServiceProvider services) =>
    [
        (DbContext)services.GetRequiredService<IJobsDbContext>(),
        services.GetRequiredService<AudienceDbContextBase>(),
        (DbContext)services.GetRequiredService<IReportingDbContext>(),
    ];

    /// <summary>How one start ended: a running host and its readiness answer, or the exception that stopped it.</summary>
    private sealed record HostStart(IServiceProvider? Services, HttpStatusCode? Ready, Exception? Failure);
}
