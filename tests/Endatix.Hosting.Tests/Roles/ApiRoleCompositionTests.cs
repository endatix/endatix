using Endatix.Framework.Modules;
using Endatix.Hosting.Roles;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Audience.Persistence;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting.Tests.Roles;

/// <summary>
/// What <c>ConfigureEndatixApi()</c> registers. The host is built but never started, so no database has to answer.
/// </summary>
public sealed class ApiRoleCompositionTests
{
    private const string JOBS_RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";
    private const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";

    [Fact]
    public void ConfigureEndatixApi_DefaultSettings_KeepsWorkerSeederAndCoreMigrations()
    {
        // Act
        var hostedServices = HostedServiceTypes(Compose());

        // Assert
        hostedServices.Should().Contain(typeof(WebHookBackgroundWorker));
        hostedServices.Should().Contain(typeof(DataSeedingService));
        hostedServices.Should().Contain(typeof(DatabaseMigrationService));
        hostedServices.Should().NotContain(typeof(ModuleSchemaMigrationService));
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
    public void ConfigureEndatixApi_RunInProcessSetToOtherThanFalse_WarnsAboutThatSetting(string key, string value)
    {
        // Act
        var services = Compose(new Dictionary<string, string?> { [key] = value });

        // Assert
        HostedServiceTypes(services).Should().ContainSingle(type => type == typeof(IgnoredSettingsWarning));
        IgnoredKeys(services).Should().Equal(key);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData(null)]
    public void ConfigureEndatixApi_RunInProcessUnsetOrFalse_WarnsAboutNothing(string? value)
    {
        // Act
        var services = Compose(new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = value, [RELAY_RUN_IN_PROCESS_KEY] = value });

        // Assert
        HostedServiceTypes(services).Should().NotContain(typeof(IgnoredSettingsWarning));
    }

    [Fact]
    public void ConfigureEndatixApi_RunInProcessUnset_TurnsBothOffInTheHostsConfiguration()
    {
        // Act
        var configuration = Compose().BuildServiceProvider().GetRequiredService<IConfiguration>();

        // Assert
        configuration[JOBS_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
        configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.FalseString);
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

    private static IReadOnlyList<string> IgnoredKeys(IServiceCollection services) =>
        ((IgnoredSettings)services.Single(descriptor => descriptor.ServiceType == typeof(IgnoredSettings)).ImplementationInstance!).Keys;

    // Development, where the host makes up the signing keys it is not given.
    private static IServiceCollection Compose(IDictionary<string, string?>? settings = null)
    {
        IServiceCollection? captured = null;
        var builder = new HostBuilder()
            .UseEnvironment(Environments.Development)
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
                    ["ConnectionStrings:DefaultConnection_DbProvider"] = "PostgreSql",
                    ["Endatix:Auth:Providers:EndatixJwt:Enabled"] = "true",
                })
                .AddInMemoryCollection(settings ?? new Dictionary<string, string?>()));

        builder.ConfigureEndatixApi().ConfigureServices(services => captured = services);
        using var host = builder.Build();
        return captured!;
    }
}
