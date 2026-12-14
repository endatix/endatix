using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class DefaultJobsHostTests(DbIntegrationFixture fixture)
{
    [Fact]
    public async Task FreshHost_ExecutesAJobWithoutAFlagOverride()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddProbe(invocations)));
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        await using var scope = host.Services.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<IBackgroundJobQueue>();

        // Act
        var id = await queue.EnqueueAsync(BackgroundJobRequest.Create(new ProbePayload(), 1), ct);
        var row = await database.WaitForStatusAsync(id, JobStatus.Completed, ct);

        // Assert
        row.Status.Should().Be(JobStatus.Completed);
        invocations.CountFor(id).Should().Be(1);
    }

    [Fact]
    public async Task DisabledHost_SkipsJobsRegistrationAndSchema()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);

        // Act
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Endatix:FeatureFlags:JobsModule", "false"));
        using var client = host.CreateClient();

        // Assert
        host.Services.GetRequiredService<IServiceProviderIsService>()
            .IsService(typeof(IBackgroundJobQueue)).Should().BeFalse();
        (await database.CountAsync("SELECT COUNT(*) FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME = 'jobs'", ct))
            .Should().Be(0);
    }

    [Fact]
    public async Task PreviouslyDisabledHost_DefaultStartupAppliesTheWholeJobsChainOnce()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using (var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider))
        await using (var disabled = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Endatix:FeatureFlags:JobsModule", "false")))
        {
            using var disabledClient = disabled.CreateClient();
        }

        // Act
        var (applied, chain) = await StartAndReadHistoryAsync(database, ct);
        var (afterRestart, _) = await StartAndReadHistoryAsync(database, ct);

        // Assert
        chain.Should().NotBeEmpty();
        applied.Should().Equal(chain);
        afterRestart.Should().Equal(chain);
    }

    private static async Task<(List<string> Applied, List<string> Chain)> StartAndReadHistoryAsync(
        JobsTestDatabase database, CancellationToken ct)
    {
        await using var host = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        using var client = host.CreateClient();
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);
        // Startup logs and swallows a failed migration; this call rethrows it.
        await host.Services.ApplyDbMigrationsAsync(NullLogger.Instance, ct);
        await using var scope = host.Services.CreateAsyncScope();
        var chain = scope.ServiceProvider.GetRequiredService<IJobsDbContext>().Database.GetMigrations().ToList();
        var applied = await database.QueryAsync(
            """SELECT "MigrationId" FROM jobs."__EFMigrationsHistory" ORDER BY "MigrationId" """,
            reader => reader.GetString(0), ct);
        return (applied, chain);
    }
}
