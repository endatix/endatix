using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Framework.Modules;
using Endatix.Hosting.Roles;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Audience.Persistence;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.AspNetCore.Builder;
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
    private const string JOBS_RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";
    private const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";

    private static readonly Dictionary<string, string?> ConnectionSettings = new()
    {
        ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
        ["ConnectionStrings:DefaultConnection_DbProvider"] = "PostgreSql",
    };

    [Fact]
    public void ConfigureEndatixJobs_DefaultSettings_RegistersNoApiOnlyHostedService()
    {
        // Act
        var hostedServices = HostedServiceTypes(Compose(builder => builder.ConfigureEndatixJobs()));

        // Assert
        hostedServices.Should().NotContain(typeof(WebHookBackgroundWorker));
        hostedServices.Should().NotContain(typeof(DataSeedingService));
    }

    [Fact]
    public void ConfigureEndatixJobs_ModulesWithSchemasOn_MigratesOnlyTheJobsSchema()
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
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(AudiencePostgreSqlDbContext));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(ReportingPostgreSqlDbContext));
    }

    [Theory]
    [InlineData(JOBS_RUN_IN_PROCESS_KEY, "false")]
    [InlineData(JOBS_RUN_IN_PROCESS_KEY, "no")]
    [InlineData(RELAY_RUN_IN_PROCESS_KEY, "false")]
    public void ConfigureEndatixJobs_RunInProcessSetToOtherThanTrue_WarnsAboutThatSetting(string key, string value)
    {
        // Act
        var services = Compose(builder => builder.ConfigureEndatixJobs(), new Dictionary<string, string?> { [key] = value });

        // Assert
        HostedServiceTypes(services).Should().ContainSingle(type => type == typeof(IgnoredSettingsWarning));
        IgnoredKeys(services).Should().Equal(key);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData(null)]
    public void ConfigureEndatixJobs_RunInProcessUnsetOrTrue_WarnsAboutNothing(string? value)
    {
        // Act
        var services = Compose(
            builder => builder.ConfigureEndatixJobs(),
            new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = value, [RELAY_RUN_IN_PROCESS_KEY] = value });

        // Assert
        HostedServiceTypes(services).Should().NotContain(typeof(IgnoredSettingsWarning));
    }

    [Fact]
    public void ConfigureEndatix_DefaultSettings_KeepsWorkerSeederAndFullMigration()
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

    [Fact]
    public void ConfigureEndatixJobs_RunInProcessFalseInAReloadedFile_StaysTrue()
    {
        // Arrange — a file provider reads its file again on reload, replacing whatever was written into its data.
        var file = Path.Combine(Path.GetTempPath(), $"jobs-role-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """{ "Endatix": { "BackgroundJobs": { "RunInProcess": false }, "Outbox": { "RunInProcess": false } } }""");
        try
        {
            using var host = new HostBuilder()
                .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
                .ConfigureAppConfiguration(configuration => configuration
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
                        ["ConnectionStrings:DefaultConnection_DbProvider"] = "PostgreSql",
                    })
                    .AddJsonFile(file))
                .ConfigureEndatixJobs()
                .Build();
            var configuration = (IConfigurationRoot)host.Services.GetRequiredService<IConfiguration>();

            // Act
            configuration.Reload();

            // Assert
            configuration[JOBS_RUN_IN_PROCESS_KEY].Should().Be(bool.TrueString);
            configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.TrueString);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ConfigureEndatixJobs_EveryJobHandler_NeedsNoTokenService()
    {
        // Arrange — the jobs host has no signing key, so a handler that needed one of these would fail when it runs.
        var services = Compose(
            builder => builder.ConfigureEndatixJobs(),
            new Dictionary<string, string?>
            {
                ["Endatix:FeatureFlags:PersonalizationModule"] = "true",
                ["Endatix:FeatureFlags:ReportingModule"] = "true",
            });
        services.AddScoped<ISubmissionAccessTokenService>(_ => throw new InvalidOperationException(nameof(ISubmissionAccessTokenService)));
        services.AddScoped<ISubmissionTokenService>(_ => throw new InvalidOperationException(nameof(ISubmissionTokenService)));
        services.AddScoped<IFormAccessTokenService>(_ => throw new InvalidOperationException(nameof(IFormAccessTokenService)));
        services.AddScoped<IUserTokenService>(_ => throw new InvalidOperationException(nameof(IUserTokenService)));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var handlers = scope.ServiceProvider.GetServices<IBackgroundJobHandler>().ToList();

        // Assert
        handlers.Should().HaveCountGreaterThan(5, "the webhook, outbox, Audience and Reporting handlers are all resolved");
    }

    [Fact]
    public async Task ConfigureEndatixJobs_RunInProcessFalseInASourceAddedAfter_RefusesToStart()
    {
        // Arrange
        using var host = new HostBuilder()
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(ConnectionSettings))
            .ConfigureEndatixJobs()
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { [RELAY_RUN_IN_PROCESS_KEY] = "false" }))
            .Build();

        // Act
        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{RELAY_RUN_IN_PROCESS_KEY}*after ConfigureEndatixJobs()*");
    }

    [Fact]
    public async Task ConfigureEndatixJobs_RunInProcessFalseAddedAfterOnAWebApplicationBuilder_RefusesToStart()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.Host.UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false);
        builder.Configuration.AddInMemoryCollection(ConnectionSettings);
        builder.Host.ConfigureEndatixJobs();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = "false" });
        await using var app = builder.Build();

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{JOBS_RUN_IN_PROCESS_KEY}*after ConfigureEndatixJobs()*");
    }

    private static IReadOnlyList<string> IgnoredKeys(IServiceCollection services) =>
        ((IgnoredSettings)services.Single(descriptor => descriptor.ServiceType == typeof(IgnoredSettings)).ImplementationInstance!).Keys;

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
