using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.Logging;
using Endatix.Framework.Modules;
using Endatix.Hosting.Builders;
using Endatix.Modules.Jobs;
using Endatix.Modules.Jobs.Api;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Tests.Builders;

/// <summary>
/// The Jobs module owns a schema and migrations, and every host registers it: only the configured provider decides
/// what it registers. The retired <c>JobsModule</c> flag no longer counts, whatever a host still sets it to.
/// </summary>
public class JobsModuleRegistrationTests
{
    private const string PostgreSqlConnectionString =
        "Host=localhost;Database=endatix;Username=endatix;Password=endatix";

    private const string RETIRED_JOBS_MODULE_KEY = "Endatix:FeatureFlags:JobsModule";

    private const string SqlServerConnectionString =
        "Server=localhost;Database=endatix;User ID=endatix;Password=endatix;TrustServerCertificate=True";

    public static TheoryData<string, string?> RetiredFlagSettings => new()
    {
        { "", "false" },
        { "", "true" },
        { "", "" },
        { "", "yes" },
        { "", null },
        { ":EnabledFor:0:Name", "AlwaysOn" },
    };

    [Theory]
    [MemberData(nameof(RetiredFlagSettings))]
    public void UseModule_RetiredJobsModuleFlagSet_RegistersBothModulesWithoutAWarning(string keySuffix, string? value)
    {
        // Arrange
        var settings = ConnectionSettings(isPostgreSql: true);
        settings[RETIRED_JOBS_MODULE_KEY + keySuffix] = value;
        var log = new CapturingLoggerProvider();
        var builder = CreateBuilder(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), log);
        var builderWarnings = log.Warnings.Count();

        // Act
        builder.UseModule(JobsModule.Instance).UseModule(JobsApiModule.Instance);

        // Assert
        builder.Modules.Should().HaveCount(2);
        log.Warnings.Skip(builderWarnings).Should().BeEmpty();
    }

    [Fact]
    public void UseModule_NoJobsSetting_RegistersTheModule()
    {
        // Arrange
        var builder = new EndatixBuilder(new ServiceCollection(), CreateConfiguration(isPostgreSql: true));

        // Act
        builder.UseModule(JobsModule.Instance);

        // Assert
        builder.Modules.Should().ContainSingle();
    }

    [Fact]
    public void ConfigureServices_ApiModuleWithoutJobsModule_ThrowsNamingJobsModule()
    {
        // Arrange
        var moduleBuilder = CreateModuleBuilder(new ServiceCollection(), isPostgreSql: true);

        // Act
        var configure = () => JobsApiModule.Instance.ConfigureServices(moduleBuilder);

        // Assert
        configure.Should().Throw<InvalidOperationException>().WithMessage($"*{nameof(JobsModule)}*");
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

    private static IConfiguration CreateConfiguration(bool isPostgreSql) =>
        new ConfigurationBuilder().AddInMemoryCollection(ConnectionSettings(isPostgreSql)).Build();

    private static EndatixBuilder CreateBuilder(IConfiguration configuration, CapturingLoggerProvider log) =>
        new(new ServiceCollection(), configuration, LoggerFactory.Create(logging => logging
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(log)));

    private static EndatixModuleBuilder CreateModuleBuilder(IServiceCollection services, bool isPostgreSql) =>
        new(services, CreateConfiguration(isPostgreSql));

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IEnumerable<string> Warnings =>
            _entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Message);

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

        public void Dispose()
        {
            // Nothing to release: the entries live as long as the test.
        }

        private sealed class CapturingLogger(List<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) => entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
