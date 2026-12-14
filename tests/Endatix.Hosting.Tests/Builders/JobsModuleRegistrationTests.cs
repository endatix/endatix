using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.Logging;
using Endatix.Framework.Modules;
using Endatix.Hosting.Builders;
using Endatix.Modules.Jobs;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Tests.Builders;

/// <summary>
/// The Jobs module owns a schema and migrations, so what a host does with it is decided entirely by the feature
/// flag and the configured provider. These are the combinations a host can actually be in.
/// </summary>
public class JobsModuleRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UseDefaults_IdleDraftSchedule_FollowsTheJobsFlag(bool enabled)
    {
        // Arrange
        var builder = CreateBuilder(enabled, isPostgreSql: true);
        builder.Configuration["Endatix:Auth:Providers:EndatixJwt:Enabled"] = "true";
        builder.Configuration["Endatix:Auth:Providers:EndatixJwt:SigningKey"] = Guid.NewGuid().ToString("N");

        // Act
        builder.UseDefaults();
        builder.FinalizeConfiguration();

        // Assert
        builder.Services.Any(descriptor => descriptor.ServiceType == typeof(IRecurringJob)
            && Equals(descriptor.ServiceKey, "IdleDraftCheckpoint")).Should().BeTrue();
        builder.Services.Any(descriptor => descriptor.ServiceType == typeof(Quartz.ISchedulerFactory)
            && Equals(descriptor.ServiceKey, "endatix-jobs")).Should().Be(enabled);
    }

    private const string PostgreSqlConnectionString =
        "Host=localhost;Database=endatix;Username=endatix;Password=endatix";

    private static readonly string JobsModuleKey =
        $"Endatix:FeatureFlags:{Endatix.Framework.FeatureFlags.FeatureFlags.JobsModule}";

    private const string SqlServerConnectionString =
        "Server=localhost;Database=endatix;User ID=endatix;Password=endatix;TrustServerCertificate=True";

    [Fact]
    public void UseModule_FlagAbsent_RegistersTheModule()
    {
        // Arrange
        var builder = CreateBuilder(flagEnabled: null, isPostgreSql: true);

        // Act
        builder.UseModule(JobsModule.Instance);

        // Assert
        builder.Modules.Should().ContainSingle();
    }

    [Fact]
    public void UseModule_FlagDisabled_DoesNotRegisterTheModule()
    {
        // Arrange
        var builder = CreateBuilder(flagEnabled: false, isPostgreSql: true);

        // Act
        builder.UseModule(JobsModule.Instance);

        // Assert
        builder.Modules.Should().BeEmpty();
    }

    [Fact]
    public void UseModule_FlagEnabled_RegistersTheModule()
    {
        // Arrange
        var builder = CreateBuilder(flagEnabled: true, isPostgreSql: true);

        // Act
        builder.UseModule(JobsModule.Instance);

        // Assert
        builder.Modules.Should().ContainSingle();
    }

    public static TheoryData<string, string?> NotBooleanFlagSettings => new()
    {
        { "", "" },
        { "", "yes" },
        { "", null },
        { ":EnabledFor:0:Name", "AlwaysOn" },
    };

    [Theory]
    [MemberData(nameof(NotBooleanFlagSettings))]
    public void UseModule_FlagNotBoolean_SkipsTheModuleWithAWarning(string keySuffix, string? value)
    {
        // Arrange
        var settings = ConnectionSettings(isPostgreSql: true);
        settings[JobsModuleKey + keySuffix] = value;
        var log = new CapturingLoggerProvider();
        var builder = CreateBuilder(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), log);

        // Act
        builder.UseModule(JobsModule.Instance);

        // Assert
        builder.Modules.Should().BeEmpty();
        log.ModuleSkips.Should().ContainSingle()
            .Which.Should().Be((LogLevel.Warning, EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean));
    }

    [Fact]
    public void UseModule_FlagDisabled_LogsTheSkipAtDebug()
    {
        // Arrange
        var log = new CapturingLoggerProvider();
        var builder = CreateBuilder(CreateConfiguration(flagEnabled: false, isPostgreSql: true), log);

        // Act
        builder.UseModule(JobsModule.Instance);

        // Assert
        log.ModuleSkips.Should().ContainSingle()
            .Which.Should().Be((LogLevel.Debug, EndatixEventIds.Hosting.ModuleSkippedFeatureFlag));
    }

    [Fact]
    public void ConfigureServices_PostgreSql_RegistersTheQueueOverAJobsContext()
    {
        // Arrange
        var services = new ServiceCollection();
        var moduleBuilder = CreateModuleBuilder(services, isPostgreSql: true);

        // Act
        JobsModule.Instance.ConfigureServices(moduleBuilder);

        // Assert
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IBackgroundJobQueue));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IJobsDbContext));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(JobsPostgreSqlDbContext));
    }

    [Fact]
    public void ConfigureServices_PostgreSql_RegistersAMigrationContributor()
    {
        // Arrange
        var moduleBuilder = CreateModuleBuilder(new ServiceCollection(), isPostgreSql: true);

        // Act
        JobsModule.Instance.ConfigureServices(moduleBuilder);

        // Assert — the module declares IHasDbMigrations, and a declared-but-absent contributor makes
        // the host log a wiring fault at every startup.
        moduleBuilder.MigrationContributorRegistered.Should().BeTrue();
    }

    [Fact]
    public void ConfigureServices_SqlServer_RegistersTheQueueOverASqlServerJobsContext()
    {
        // Arrange — reaching ConfigureServices means the flag is on, so the host asked for jobs.
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext>(_ => Substitute.For<ITenantContext>());
        var moduleBuilder = CreateModuleBuilder(services, isPostgreSql: false);

        // Act
        JobsModule.Instance.ConfigureServices(moduleBuilder);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var jobsContext = scope.ServiceProvider.GetRequiredService<IJobsDbContext>();

        // Assert — only the active provider's context exists, so nothing can migrate the other provider's chain.
        jobsContext.Should().BeOfType<JobsSqlServerDbContext>();
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IBackgroundJobQueue));
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(JobsPostgreSqlDbContext));
        moduleBuilder.MigrationContributorRegistered.Should().BeTrue();
    }

    private static Dictionary<string, string?> ConnectionSettings(bool isPostgreSql) => new()
    {
        ["ConnectionStrings:DefaultConnection"] = isPostgreSql ? PostgreSqlConnectionString : SqlServerConnectionString,
        ["ConnectionStrings:DefaultConnection_DbProvider"] = isPostgreSql ? "postgresql" : "sqlserver",
    };

    private static IConfiguration CreateConfiguration(bool? flagEnabled, bool isPostgreSql)
    {
        var settings = ConnectionSettings(isPostgreSql);

        if (flagEnabled is not null)
        {
            settings[JobsModuleKey] = flagEnabled.Value.ToString();
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static EndatixBuilder CreateBuilder(bool? flagEnabled, bool isPostgreSql) =>
        new(new ServiceCollection(), CreateConfiguration(flagEnabled, isPostgreSql));

    private static EndatixBuilder CreateBuilder(IConfiguration configuration, CapturingLoggerProvider log) =>
        new(new ServiceCollection(), configuration, LoggerFactory.Create(logging => logging
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(log)));

    private static EndatixModuleBuilder CreateModuleBuilder(IServiceCollection services, bool isPostgreSql) =>
        new(services, CreateConfiguration(flagEnabled: true, isPostgreSql));

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private static readonly int[] ModuleSkipEvents =
        [
            EndatixEventIds.Hosting.ModuleSkippedFeatureFlag,
            EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean,
        ];

        private readonly List<(LogLevel Level, int EventId)> _entries = [];

        public IEnumerable<(LogLevel Level, int EventId)> ModuleSkips =>
            _entries.Where(entry => ModuleSkipEvents.Contains(entry.EventId));

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

        public void Dispose()
        {
            // Nothing to release: the entries live as long as the test.
        }

        private sealed class CapturingLogger(List<(LogLevel Level, int EventId)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) => entries.Add((logLevel, eventId.Id));
        }
    }
}
