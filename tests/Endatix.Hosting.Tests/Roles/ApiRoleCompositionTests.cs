using Endatix.Core.UseCases.FormDrafts;
using Endatix.Framework.Modules;
using Endatix.Hosting.Roles;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Audience.Persistence;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Tests.Roles;

/// <summary>
/// What <c>ConfigureEndatixApi()</c> registers. The host is built but never started, so no database has to answer.
/// </summary>
public sealed class ApiRoleCompositionTests
{
    private const string JOBS_RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";
    private const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";

    private static readonly Dictionary<string, string?> _baseSettings = new()
    {
        ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
        ["ConnectionStrings:DefaultConnection_DbProvider"] = "PostgreSql",
        ["Endatix:Auth:Providers:EndatixJwt:Enabled"] = "true",
    };

    [Fact]
    public void ConfigureEndatixApi_DefaultSettings_KeepsSeederAndCoreMigrations()
    {
        // Act
        var hostedServices = HostedServiceTypes(Compose());

        // Assert
        hostedServices.Should().Contain(typeof(DataSeedingService));
        hostedServices.Should().Contain(typeof(DatabaseMigrationService));
        hostedServices.Should().NotContain(typeof(ModuleSchemaMigrationService));
    }

    [Fact]
    public void ConfigureEndatixApi_DefaultSettings_RequiresTheDuplicateKeyCheckItServes()
    {
        // Act
        var services = Compose();

        // Assert
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(RequiredFormDefinitionCheck));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IFormDefinitionCheck)
            && descriptor.Lifetime == ServiceLifetime.Singleton);
    }

    [Fact]
    public void ConfigureEndatixApi_DefaultSettings_RegistersTheRunInProcessCheckBeforeTheMigration()
    {
        // Act
        var services = Compose();

        // Assert
        HostedServiceIndex(services, typeof(RunInProcessCheck)).Should()
            .BeGreaterThanOrEqualTo(0).And.BeLessThan(HostedServiceIndex(services, typeof(DatabaseMigrationService)));
    }

    [Fact]
    public void ConfigureEndatixApi_ModulesWithSchemasOn_MigratesEveryModuleSchemaButJobs()
    {
        // Arrange
        var everyModuleOn = new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:PersonalizationModule"] = "true",
            ["Endatix:FeatureFlags:ReportingModule"] = "true",
        };

        // Act
        var contexts = MigratedModuleContexts(Compose(everyModuleOn));

        // Assert
        contexts.Should().BeEquivalentTo([typeof(AudiencePostgreSqlDbContext), typeof(ReportingPostgreSqlDbContext)]);
    }

    [Theory]
    [InlineData(JOBS_RUN_IN_PROCESS_KEY, "true")]
    [InlineData(JOBS_RUN_IN_PROCESS_KEY, "yes")]
    [InlineData(RELAY_RUN_IN_PROCESS_KEY, "True")]
    public void ConfigureEndatixApi_RunInProcessSetToOtherThanFalse_ReportsThatSettingAsIgnored(string key, string value)
    {
        // Act
        var ignored = IgnoredKeys(new Dictionary<string, string?> { [key] = value });

        // Assert
        ignored.Should().Equal(key);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData(null)]
    public void ConfigureEndatixApi_RunInProcessUnsetOrFalse_ReportsNoSettingAsIgnored(string? value)
    {
        // Act
        var ignored = IgnoredKeys(new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = value, [RELAY_RUN_IN_PROCESS_KEY] = value });

        // Assert
        ignored.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    public void ConfigureEndatixApi_RunInProcessUnsetOrTrue_TurnsBothOffInTheHostsConfiguration(string? value)
    {
        // Arrange
        var settings = new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = value, [RELAY_RUN_IN_PROCESS_KEY] = value };

        // Act
        var configuration = Compose(settings).BuildServiceProvider().GetRequiredService<IConfiguration>();

        // Assert
        configuration[JOBS_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
        configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
    }

    [Fact]
    public void ConfigureEndatixApi_RunInProcessTrueInAReloadedFile_StaysFalse()
    {
        // Arrange — a file provider reads its file again on reload, replacing whatever was written into its data.
        var file = Path.Combine(Path.GetTempPath(), $"api-role-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """{ "Endatix": { "BackgroundJobs": { "RunInProcess": true }, "Outbox": { "RunInProcess": true } } }""");
        try
        {
            using var host = new HostBuilder()
                .UseEnvironment(Environments.Development)
                .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
                .ConfigureAppConfiguration(configuration => configuration
                    .AddInMemoryCollection(_baseSettings)
                    .AddJsonFile(file))
                .ConfigureEndatixApi()
                .Build();
            var configuration = (IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>();

            // Act
            configuration.Reload();

            // Assert
            configuration[JOBS_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
            configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ConfigureEndatixApi_RunInProcessTrueInASourceAddedAfter_RefusesToStart()
    {
        // Arrange
        using var host = new HostBuilder()
            .UseEnvironment(Environments.Development)
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_baseSettings))
            .ConfigureEndatixApi()
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { [RELAY_RUN_IN_PROCESS_KEY] = "true" }))
            .Build();

        // Act
        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{RELAY_RUN_IN_PROCESS_KEY}*after ConfigureEndatixApi()*");
    }

    [Fact]
    public async Task ConfigureEndatixApi_RunInProcessTrueAddedAfterOnAWebApplicationBuilder_RefusesToStart()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Host.UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false);
        builder.Configuration.AddInMemoryCollection(_baseSettings);
        builder.Host.ConfigureEndatixApi();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = "true" });
        await using var app = builder.Build();

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{JOBS_RUN_IN_PROCESS_KEY}*after ConfigureEndatixApi()*");
    }

    [Fact]
    public async Task ConfigureEndatixApi_RunInProcessWrittenAfterOnAWebApplicationBuilder_RefusesToStartNamingTheWrite()
    {
        // Arrange — an indexer write reaches every provider, the role's own included.
        var builder = DevelopmentWebApplicationBuilder();
        builder.Host.ConfigureEndatixApi();
        builder.Configuration[RELAY_RUN_IN_PROCESS_KEY] = "true";
        await using var app = builder.Build();

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"{RELAY_RUN_IN_PROCESS_KEY} is set to 'true' after ConfigureEndatixApi()*direct write*");
    }

    [Fact]
    public async Task ConfigureEndatixApi_RunInProcessWrittenBeforeOnAWebApplicationBuilder_WarnsAboutThatSetting()
    {
        // Arrange
        var builder = DevelopmentWebApplicationBuilder();
        builder.Configuration[RELAY_RUN_IN_PROCESS_KEY] = "true";
        builder.Host.ConfigureEndatixApi();
        var logs = new WarningCapture();
        builder.Logging.AddProvider(logs);
        await using var app = builder.Build();
        var warning = app.Services.GetServices<IHostedService>().OfType<IgnoredSettingsWarning>().Single();

        // Act
        await warning.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        app.Configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
        logs.Messages.Should().ContainSingle(message =>
            message.Contains(RELAY_RUN_IN_PROCESS_KEY, StringComparison.Ordinal) && message.Contains("on an API host", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigureEndatixApi_RunInProcessTrueInASourceInsertedBeforeTheRolesOnAWebApplicationBuilder_WarnsAboutThatSetting()
    {
        // Arrange — inserting rebuilds every provider in list order, so the inserted value loses to the role's.
        var builder = DevelopmentWebApplicationBuilder();
        builder.Host.ConfigureEndatixApi();
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = "true" },
        });
        var logs = new WarningCapture();
        builder.Logging.AddProvider(logs);
        await using var app = builder.Build();
        var warning = app.Services.GetServices<IHostedService>().OfType<IgnoredSettingsWarning>().Single();

        // Act
        await warning.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        app.Configuration[JOBS_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
        logs.Messages.Should().ContainSingle(message => message.Contains(JOBS_RUN_IN_PROCESS_KEY, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigureEndatixApi_RunInProcessWrittenAfterThenSourcesRebuilt_WarnsAboutThatSetting()
    {
        // Arrange — inserting a source rebuilds every provider in list order after the write.
        var builder = DevelopmentWebApplicationBuilder();
        builder.Host.ConfigureEndatixApi();
        builder.Configuration[RELAY_RUN_IN_PROCESS_KEY] = "true";
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource());
        var logs = new WarningCapture();
        builder.Logging.AddProvider(logs);
        await using var app = builder.Build();
        var warning = app.Services.GetServices<IHostedService>().OfType<IgnoredSettingsWarning>().Single();

        // Act
        await warning.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        app.Configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
        logs.Messages.Should().ContainSingle(message => message.Contains(RELAY_RUN_IN_PROCESS_KEY, StringComparison.Ordinal));
    }

    private static WebApplicationBuilder DevelopmentWebApplicationBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Host.UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false);
        builder.Configuration.AddInMemoryCollection(_baseSettings);
        return builder;
    }

    private static List<Type> HostedServiceTypes(IServiceCollection services) =>
        [.. services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType is not null)
            .Select(descriptor => descriptor.ImplementationType!)];

    private static List<Type> MigratedModuleContexts(IServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        return [.. provider.GetServices<IDbContextMigrationContributor>().Select(contributor => contributor.GetType().GetGenericArguments().Single())];
    }

    private static List<string> IgnoredKeys(IDictionary<string, string?> settings)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Environments.Development)
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration
                .AddInMemoryCollection(_baseSettings)
                .AddInMemoryCollection(settings))
            .ConfigureEndatixApi()
            .Build();
        return RunInProcessSettings.IgnoredKeys(host.Services.GetRequiredService<IConfiguration>(), HostRole.Api);
    }

    // Development, where the host makes up the signing keys it is not given.
    private static IServiceCollection Compose(IDictionary<string, string?>? settings = null)
    {
        IServiceCollection? captured = null;
        var builder = new HostBuilder()
            .UseEnvironment(Environments.Development)
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration
                .AddInMemoryCollection(_baseSettings)
                .AddInMemoryCollection(settings ?? new Dictionary<string, string?>()));

        builder.ConfigureEndatixApi().ConfigureServices(services => captured = services);
        using var host = builder.Build();
        return captured!;
    }

    // A factory registration shows its type only once it runs; the search stops at the first match.
    private static int HostedServiceIndex(IServiceCollection services, Type type)
    {
        using var provider = services.BuildServiceProvider();
        return services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .ToList()
            .FindIndex(descriptor => (descriptor.ImplementationType ?? descriptor.ImplementationFactory?.Invoke(provider).GetType()) == type);
    }
}
