using System.Data.Common;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.IntegrationTests;

/// <summary>
/// A host whose startup migrations fail does not start, whatever its role, and says once which migration of which
/// module failed. A host stopped while it migrates reports no failure. Each test runs on a database of its own.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
[Trait("Lane", "Jobs")]
public sealed class StartupMigrationFailureTests(DbIntegrationFixture fixture)
{
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Combined_host_does_not_start_when_a_migration_fails()
    {
        // Arrange
        await using var database = await JobsTestDatabase.CreateAsync(fixture, TestContext.Current.CancellationToken);
        using var logs = new CapturingLoggerProvider();
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => RegisterFailingMigration(services, database, logs)));

        // Act
        var start = () => host.CreateClient();

        // Assert
        start.Should().Throw<DbException>().WithMessage("*TableThatIsMissing*");
        ShouldNameTheFailedMigrationOnce(logs);
    }

    [Fact]
    public async Task Api_host_does_not_start_when_a_migration_fails()
    {
        // Arrange: the jobs host creates the jobs schema, without which an API host does not start at all.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct);
        using var logs = new CapturingLoggerProvider();

        // Act
        var start = () => RoleHost.StartApiAsync(database, ct, WithFailingMigration(database, logs));

        // Assert
        await start.Should().ThrowAsync<DbException>().WithMessage("*TableThatIsMissing*");
        ShouldNameTheFailedMigrationOnce(logs);
    }

    [Fact]
    public async Task Jobs_host_does_not_start_when_a_migration_fails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        using var logs = new CapturingLoggerProvider();

        // Act
        var start = () => RoleHost.StartJobsAsync(database, ct, WithFailingMigration(database, logs));

        // Assert
        await start.Should().ThrowAsync<DbException>().WithMessage("*TableThatIsMissing*");
        ShouldNameTheFailedMigrationOnce(logs);
    }

    [Fact]
    public async Task Host_stopped_while_it_migrates_reports_no_failed_migration()
    {
        // Arrange: another session holds EF Core's migration lock, so the host waits inside its first migration.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        using var logs = new CapturingLoggerProvider();
        await using var provider = (ServiceProvider)IntegrationCoreMigrationTestHelper.BuildServiceProvider(
            database.ConnectionString,
            database.Provider,
            services => services
                .AddSingleton<IHostApplicationLifetime, StoppableLifetime>()
                .AddSingleton<ILoggerProvider>(logs));
        var lifetime = provider.GetRequiredService<IHostApplicationLifetime>();
        var service = new DatabaseMigrationService(
            provider,
            Options.Create(new DataOptions { EnableAutoMigrations = true }),
            provider.GetRequiredService<ILogger<DatabaseMigrationService>>());
        await using var migrationLock = await HeldMigrationLock.TakeAsync(database, ct);

        // Act
        var start = service.StartAsync(lifetime.ApplicationStopping);
        var waited = await JobsTestWait.UntilAsync(() => migrationLock.IsWaitedForAsync(ct), _patience, ct);
        lifetime.StopApplication();
        var stopped = async () => await start.WaitAsync(_patience, ct);

        // Assert
        waited.Should().BeTrue("the host must be inside a migration when it is stopped");
        await stopped.Should().NotThrowAsync();
        logs.Entries.Should().NotContain(entry => entry.Message.Contains("Database migrations of", StringComparison.Ordinal)
            || entry.Message.Contains("ApplyDbMigrations failed", StringComparison.Ordinal));
    }

    private static RoleHostSetup WithFailingMigration(JobsTestDatabase database, CapturingLoggerProvider logs) =>
        new() { ConfigureServices = services => RegisterFailingMigration(services, database, logs) };

    private static void RegisterFailingMigration(IServiceCollection services, JobsTestDatabase database, CapturingLoggerProvider logs)
    {
        FailingMigrationDbContext.Register(services, database.Provider, database.ConnectionString);
        services.AddSingleton<ILoggerProvider>(logs);
    }

    private static void ShouldNameTheFailedMigrationOnce(CapturingLoggerProvider logs)
    {
        var (level, message) = logs.Entries.Should()
            .ContainSingle(entry => entry.Message.Contains(FailingMigrationDbContext.FAILING_MIGRATION, StringComparison.Ordinal))
            .Subject;
        level.Should().Be(LogLevel.Error);
        message.Should().Contain(nameof(FailingMigrationDbContext)).And.Contain("Endatix.IntegrationTests");
        logs.Entries.Should().NotContain(entry => entry.Message.Contains("ApplyDbMigrations failed", StringComparison.Ordinal));
    }

    private sealed class StoppableLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stopping.Cancel();

        public void Dispose() => _stopping.Dispose();
    }
}
