using System.Data.Common;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests;

/// <summary>
/// A host whose startup migrations fail does not start, whatever its role, and says once which migration of which
/// module failed. A host stopped while it migrates starts nothing more and reports no failure. Each test runs on a database of its own.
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
    public async Task Host_stopped_while_it_migrates_starts_nothing_more_and_reports_no_failed_migration()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var migrationLock = await HeldMigrationLock.TakeAsync(database, ct);
        using var logs = new CapturingLoggerProvider();
        var nextService = new StartRecorder();
        IHostApplicationLifetime? lifetime = null;
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.Insert(IndexOfMigrations(services) + 1, ServiceDescriptor.Singleton<IHostedService>(nextService));
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(provider =>
            {
                lifetime = provider.GetRequiredService<IHostApplicationLifetime>();
                return new StartRecorder();
            }));
        }));

        // Act
        var start = Task.Run(() => host.CreateClient(), ct);
        var waited = await JobsTestWait.UntilAsync(() => migrationLock.IsWaitedForAsync(ct), _patience, ct);
        lifetime!.StopApplication();
        var stopped = () => start.WaitAsync(_patience, ct);

        // Assert
        waited.Should().BeTrue("the host must be inside a migration when it is stopped");
        await stopped.Should().ThrowAsync<Exception>().Where(exception => IsCancellation(exception));
        nextService.Started.Should().BeFalse("a stopped host must not go on starting on an unmigrated database");
        logs.Entries.Should().NotContain(entry => IsFailedMigration(entry.Message));
    }

    [Fact]
    public async Task Start_that_times_out_while_it_migrates_names_the_context()
    {
        // Arrange: a startup timeout cancels the start's token, as here, while the application is not stopping.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct);
        await using var migrationLock = await HeldMigrationLock.TakeAsync(database, ct);
        using var logs = new CapturingLoggerProvider();
        using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var setup = new RoleHostSetup { ConfigureServices = services => services.AddSingleton<ILoggerProvider>(logs) };

        // Act
        var start = RoleHost.StartApiAsync(database, startTimeout.Token, setup);
        var waited = await JobsTestWait.UntilAsync(() => migrationLock.IsWaitedForAsync(ct), _patience, ct);
        await startTimeout.CancelAsync();
        var timedOut = () => start.WaitAsync(_patience, ct);

        // Assert
        waited.Should().BeTrue("the host must be inside a migration when its start times out");
        await timedOut.Should().ThrowAsync<Exception>().Where(exception => IsCancellation(exception));
        logs.Entries.Should().ContainSingle(entry => IsFailedMigration(entry.Message))
            .Which.Message.Should().Contain(nameof(AppDbContext));
    }

    private static int IndexOfMigrations(IServiceCollection services) =>
        services.ToList().FindIndex(descriptor => descriptor.ImplementationType == typeof(DatabaseMigrationService));

    // The SQL Server driver reports a cancelled command as its own error.
    private static bool IsCancellation(Exception exception) => exception is OperationCanceledException or SqlException;

    private static bool IsFailedMigration(string message) =>
        message.Contains("Database migrations of", StringComparison.Ordinal);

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

    private sealed class StartRecorder : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
