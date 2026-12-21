using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Common;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Framework.Modules;
using Endatix.Hosting.Roles;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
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
/// What <c>ConfigureEndatixJobs()</c> registers, beside what <c>ConfigureEndatix()</c> still registers. The host is
/// built but never started, so no database has to answer.
/// </summary>
public sealed class JobsRoleCompositionTests
{
    private const string JOBS_RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";
    private const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";

    private static readonly Dictionary<string, string?> _connectionSettings = new()
    {
        ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=endatix;Username=endatix;Password=endatix",
        ["ConnectionStrings:DefaultConnection_DbProvider"] = "PostgreSql",
        // A jobs host signs the review tokens of publication checks, so it does not start without this key.
        ["Endatix:Submissions:AccessTokenSigningKey"] = "jobs-role-composition-tests-submission-signing-key",
    };

    [Fact]
    public void ConfigureEndatixJobs_DefaultSettings_RegistersNoApiOnlyHostedService()
    {
        // Act
        var services = Compose(builder => builder.ConfigureEndatixJobs());

        // Assert
        HostedServiceTypes(services).Should().NotContain(typeof(WebHookBackgroundWorker));
        HostedServiceTypes(services).Should().NotContain(typeof(DataSeedingService));
    }

    [Fact]
    public void ConfigureEndatixJobs_DefaultSettings_RequiresNoDraftCheck()
    {
        // Act
        var services = Compose(builder => builder.ConfigureEndatixJobs());

        // Assert
        services.Should().NotContain(
            descriptor => descriptor.ServiceType == typeof(RequiredFormDefinitionCheck),
            "a jobs host serves no draft check, so it must not refuse to start for want of one");
    }

    [Fact]
    public void ConfigureEndatixJobs_DefaultSettings_RegistersNoInMemoryWebHookService()
    {
        // Act
        var services = Compose(builder => builder.ConfigureEndatixJobs());

        // Assert
        services.Should().NotContain(
            descriptor => descriptor.ServiceType == typeof(IWebHookService),
            "nothing on a jobs host drains the in-memory queue that service fills");
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IBackgroundTasksQueue), "nothing on a jobs host drains it");
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(WebHookServer));
    }

    [Fact]
    public void ConfigureEndatixJobs_DefaultSettings_RegistersTheRunInProcessCheckBeforeTheMigration()
    {
        // Act
        var services = Compose(builder => builder.ConfigureEndatixJobs());

        // Assert
        HostedServiceIndex(services, typeof(RunInProcessCheck)).Should()
            .BeGreaterThanOrEqualTo(0).And.BeLessThan(HostedServiceIndex(services, typeof(ModuleSchemaMigrationService)));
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

    [Fact]
    public void ConfigureEndatixJobs_PrivateNetworkTargetsAllowed_RegistersTheConfiguredPolicy()
    {
        // Arrange
        var services = Compose(
            builder => builder.ConfigureEndatixJobs(),
            new Dictionary<string, string?> { ["Endatix:WebHooks:ServerSettings:AllowPrivateNetworkTargets"] = "true" });
        using var provider = services.BuildServiceProvider();

        // Act
        var policy = provider.GetRequiredService<OutboundAddressPolicy>();

        // Assert
        policy.AllowPrivateNetworkTargets.Should().BeTrue("the jobs host sends the webhooks, so it applies the switch");
    }

    [Theory]
    [InlineData(JOBS_RUN_IN_PROCESS_KEY, "false")]
    [InlineData(JOBS_RUN_IN_PROCESS_KEY, "no")]
    [InlineData(RELAY_RUN_IN_PROCESS_KEY, "false")]
    public void ConfigureEndatixJobs_RunInProcessSetToOtherThanTrue_ReportsThatSettingAsIgnored(string key, string value)
    {
        // Act
        var ignored = IgnoredKeys(builder => builder.ConfigureEndatixJobs(), new Dictionary<string, string?> { [key] = value });

        // Assert
        ignored.Should().Equal(key);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData(null)]
    public void ConfigureEndatixJobs_RunInProcessUnsetOrTrue_ReportsNoSettingAsIgnored(string? value)
    {
        // Act
        var ignored = IgnoredKeys(
            builder => builder.ConfigureEndatixJobs(),
            new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = value, [RELAY_RUN_IN_PROCESS_KEY] = value });

        // Assert
        ignored.Should().BeEmpty();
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
                    .AddInMemoryCollection(_connectionSettings)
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
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(_connectionSettings))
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
        builder.Configuration.AddInMemoryCollection(_connectionSettings);
        builder.Host.ConfigureEndatixJobs();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = "false" });
        await using var app = builder.Build();

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{JOBS_RUN_IN_PROCESS_KEY}*after ConfigureEndatixJobs()*");
    }

    [Fact]
    public async Task ConfigureEndatixJobs_RunInProcessWrittenAfterOnAWebApplicationBuilder_RefusesToStartNamingTheWrite()
    {
        // Arrange — an indexer write reaches every provider, the role's own included.
        var builder = WebApplication.CreateBuilder();
        builder.Host.UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false);
        builder.Configuration.AddInMemoryCollection(_connectionSettings);
        builder.Host.ConfigureEndatixJobs();
        builder.Configuration[RELAY_RUN_IN_PROCESS_KEY] = "false";
        await using var app = builder.Build();

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"{RELAY_RUN_IN_PROCESS_KEY} is set to 'false' after ConfigureEndatixJobs()*direct write*");
    }

    [Fact]
    public void ConfigureEndatixJobs_RunInProcessFalseInAnEarlierEnvironmentVariable_ReportsThatSettingAsIgnored()
    {
        // Arrange — a prefix of its own keeps the variable away from hosts other tests build at the same time.
        const string prefix = "E2067_JOBS_ROLE_TEST_";
        Environment.SetEnvironmentVariable($"{prefix}Endatix__BackgroundJobs__RunInProcess", "false");
        try
        {
            // Act
            var ignored = IgnoredKeys(builder => builder
                .ConfigureAppConfiguration(configuration => configuration.AddEnvironmentVariables(prefix))
                .ConfigureEndatixJobs());

            // Assert
            ignored.Should().Equal(JOBS_RUN_IN_PROCESS_KEY);
        }
        finally
        {
            Environment.SetEnvironmentVariable($"{prefix}Endatix__BackgroundJobs__RunInProcess", null);
        }
    }

    [Fact]
    public async Task ConfigureEndatixJobs_RunInProcessWrittenBeforeOnAWebApplicationBuilder_WarnsAboutThatSetting()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder();
        builder.Host.UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false);
        builder.Configuration.AddInMemoryCollection(_connectionSettings);
        builder.Configuration[RELAY_RUN_IN_PROCESS_KEY] = "false";
        builder.Host.ConfigureEndatixJobs();
        var logs = new WarningCapture();
        builder.Logging.AddProvider(logs);
        await using var app = builder.Build();
        var warning = app.Services.GetServices<IHostedService>().OfType<IgnoredSettingsWarning>().Single();

        // Act
        await warning.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        app.Configuration[RELAY_RUN_IN_PROCESS_KEY].Should().Be(bool.TrueString);
        logs.Messages.Should().ContainSingle(message => message.Contains(RELAY_RUN_IN_PROCESS_KEY, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigureEndatixJobs_RunInProcessFalseInASourceInsertedBeforeTheRolesOnAWebApplicationBuilder_WarnsAboutThatSetting()
    {
        // Arrange — inserting rebuilds every provider in list order, so the inserted value loses to the role's.
        var builder = WebApplication.CreateBuilder();
        builder.Host.UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false);
        builder.Configuration.AddInMemoryCollection(_connectionSettings);
        builder.Host.ConfigureEndatixJobs();
        builder.Configuration.Sources.Insert(0, new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { [JOBS_RUN_IN_PROCESS_KEY] = "false" },
        });
        var logs = new WarningCapture();
        builder.Logging.AddProvider(logs);
        await using var app = builder.Build();
        var warning = app.Services.GetServices<IHostedService>().OfType<IgnoredSettingsWarning>().Single();

        // Act
        await warning.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        logs.Messages.Should().ContainSingle(message => message.Contains(JOBS_RUN_IN_PROCESS_KEY, StringComparison.Ordinal));
    }

    private static List<Type> HostedServiceTypes(IServiceCollection services) =>
        [.. services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType is not null)
            .Select(descriptor => descriptor.ImplementationType!)];

    private static List<string> IgnoredKeys(Func<IHostBuilder, IHostBuilder> configure, IDictionary<string, string?>? settings = null)
    {
        var builder = new HostBuilder()
            .UseDefaultServiceProvider(provider => provider.ValidateOnBuild = false)
            .ConfigureAppConfiguration(configuration => configuration
                .AddInMemoryCollection(_connectionSettings)
                .AddInMemoryCollection(settings ?? new Dictionary<string, string?>()));
        using var host = configure(builder).Build();
        return RunInProcessSettings.IgnoredKeys(host.Services.GetRequiredService<IConfiguration>(), HostRole.Jobs);
    }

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
                .AddInMemoryCollection(_connectionSettings)
                .AddInMemoryCollection(settings ?? new Dictionary<string, string?>()));

        configure(builder).ConfigureServices(services => captured = services);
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
