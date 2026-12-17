using Endatix.Framework.Modules;
using Endatix.Hosting.Roles;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting.Tests.Roles;

/// <summary>
/// What <c>ConfigureEndatixJobs()</c> registers, beside what <c>ConfigureEndatix()</c> still registers. The host is
/// built but never started, so no database has to answer.
/// </summary>
public sealed class JobsRoleCompositionTests
{
    private const string RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";

    [Fact]
    public void ConfigureEndatixJobs_RegistersNoApiOnlyBackgroundService()
    {
        // Act
        var hostedServices = HostedServiceTypes(Compose(builder => builder.ConfigureEndatixJobs()));

        // Assert
        hostedServices.Should().NotContain(typeof(WebHookBackgroundWorker));
        hostedServices.Should().NotContain(typeof(DataSeedingService));
    }

    [Fact]
    public void ConfigureEndatixJobs_MigratesOnlyTheJobsSchema()
    {
        // Arrange — the Audience and Reporting modules are on, and each brings a schema of its own.
        var everyModuleOn = new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:PersonalizationModule"] = "true",
            ["Endatix:FeatureFlags:ReportingModule"] = "true",
        };

        // Act
        var services = Compose(builder => builder.ConfigureEndatixJobs(), everyModuleOn);

        // Assert
        var hostedServices = HostedServiceTypes(services);
        hostedServices.Should().NotContain(typeof(DatabaseMigrationService));
        hostedServices.Should().ContainSingle(type => type == typeof(ModuleSchemaMigrationService));
        services.Count(descriptor => descriptor.ServiceType == typeof(IDbContextMigrationContributor))
            .Should().Be(1, "only the Jobs module's schema is migrated");
    }

    [Theory]
    [InlineData("false", 1)]
    [InlineData("no", 1)]
    [InlineData("true", 0)]
    [InlineData("True", 0)]
    [InlineData(null, 0)]
    public void ConfigureEndatixJobs_RunInProcessSetting_WarnsOnlyWhenItIsNotTrue(string? runInProcess, int warnings)
    {
        // Act
        var hostedServices = HostedServiceTypes(Compose(
            builder => builder.ConfigureEndatixJobs(),
            new Dictionary<string, string?> { [RUN_IN_PROCESS_KEY] = runInProcess }));

        // Assert
        hostedServices.Count(type => type == typeof(RunInProcessIgnoredWarning)).Should().Be(warnings);
    }

    [Fact]
    public void ConfigureEndatix_StillRegistersTheWebHookWorkerTheSeederAndEveryMigration()
    {
        // Arrange — Development, where the combined host makes up the signing keys it is not given.
        var signInOn = new Dictionary<string, string?> { ["Endatix:Auth:Providers:EndatixJwt:Enabled"] = "true" };

        // Act
        var hostedServices = HostedServiceTypes(Compose(builder => builder.ConfigureEndatix(), signInOn, Environments.Development));

        // Assert
        hostedServices.Should().Contain(typeof(WebHookBackgroundWorker));
        hostedServices.Should().Contain(typeof(DataSeedingService));
        hostedServices.Should().Contain(typeof(DatabaseMigrationService));
        hostedServices.Should().NotContain(typeof(ModuleSchemaMigrationService));
    }

    private static List<Type> HostedServiceTypes(IServiceCollection services) =>
        [.. services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType is not null)
            .Select(descriptor => descriptor.ImplementationType!)];

    private static IServiceCollection Compose(
        Func<IHostBuilder, IHostBuilder> configure,
        IDictionary<string, string?>? settings = null,
        string environment = "Staging")
    {
        IServiceCollection? captured = null;
        var builder = new HostBuilder()
            .UseEnvironment(environment)
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
                    ["ConnectionStrings:DefaultConnection_DbProvider"] = "PostgreSql",
                })
                .AddInMemoryCollection(settings ?? new Dictionary<string, string?>()));

        configure(builder).ConfigureServices(services => captured = services);
        using var host = builder.Build();
        return captured!;
    }
}
