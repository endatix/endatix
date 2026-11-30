extern alias EndatixWebHost;

using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Quartz;

namespace Endatix.IntegrationTests;

/// <summary>
/// Each job type runs with the settings its owner declares in code unless the host's configuration sets them: on a
/// host built on the packages rather than on <c>Endatix.WebHost</c>'s own appsettings files, on
/// <c>Endatix.WebHost</c> as shipped, and with a global setting the host configures.
/// </summary>
[Collection(nameof(JobStoreTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class JobTypeDefaultsTests(DbIntegrationFixture fixture)
{
    private const string WebHook = "WebHookDelivery";
    private const string ReportingFlatten = "ReportingFlattenSubmission";

    private static readonly BackgroundJobTypePolicy TunedWebHook = new(
        MaxAttempts: 8,
        MaxRuntime: TimeSpan.FromMinutes(5),
        BackoffBase: TimeSpan.FromSeconds(10),
        BackoffCap: TimeSpan.FromSeconds(3600),
        MaxConcurrency: 4,
        Retention: TimeSpan.FromDays(3));

    private static readonly BackgroundJobTypePolicy TunedReporting = new(
        MaxAttempts: 5,
        MaxRuntime: TimeSpan.FromMinutes(10),
        BackoffBase: TimeSpan.FromSeconds(10),
        BackoffCap: TimeSpan.FromSeconds(600),
        MaxConcurrency: 2,
        Retention: TimeSpan.FromDays(3));

    [Fact]
    public async Task Webhook_jobs_run_four_at_a_time_on_a_host_without_job_settings()
    {
        // Arrange — the webhook handler is swapped for one that holds its slot, leaving the declared settings.
        var ct = TestContext.Current.CancellationToken;
        var runs = new NamedProbeRuns();
        await using var host = await HostWithoutJobSettingsAsync(fixture, services => ReplaceWebHookHandler(services, runs), ct);

        // A host without job settings keeps the 30 s shutdown wait, so nothing may still hold a slot at teardown.
        using var releaseAtTeardown = runs.ReleaseAllOnDispose();
        await BackgroundWork.Of(host.Services).StartJobsAsync(ct);

        // Act — every job holds its slot until released, so a fifth could only start by taking a slot past the cap.
        var webhooks = await EnqueueAsync(
            host.Services,
            Enumerable.Range(0, 6).Select(_ => NamedProbeHandler.HeldUntilReleased(WebHook)).ToList(),
            ct);
        await JobsTestWait.UntilAsync(() => Task.FromResult(runs.Count >= 4), TimeSpan.FromSeconds(15), ct);

        // Longer than the shipped 2 s idle wait, so the scheduler had another acquisition in which to take a fifth.
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        var processing = await host.Database.CountAsync(
            $"""SELECT count(*) FROM jobs."BackgroundJobs" WHERE "Status" = 1 AND "Id" IN ({webhooks.IdList()})""", ct);
        var peak = runs.PeakConcurrency(WebHook);
        runs.Release(WebHook);

        // Assert
        host.Services.GetRequiredService<IConfiguration>().GetSection("Endatix:BackgroundJobs").GetChildren()
            .Should().BeEmpty();
        processing.Should().Be(4);
        peak.Should().Be(4);
    }

    [Fact]
    public async Task Reporting_jobs_get_their_declared_settings_and_threads_on_a_host_without_job_settings()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HostWithoutJobSettingsAsync(fixture, _ => { }, ct);

        // Act
        var policies = host.Services.GetRequiredService<JobTypePolicies>();
        var plan = QuartzRegistration.Build(host.Services.GetRequiredService<JobHandlerRegistry>().JobTypes, policies);
        var threads = host.Services.GetRequiredService<IOptionsMonitor<ThreadPoolOptions>>()
            .Get(QuartzRegistration.SchedulerName).MaxConcurrency;

        // Each declared recurring schedule reserves a thread, as does Jobs' built-in retention job.
        var recurring = host.Services.GetServices<RecurringJobSchedule>().Select(schedule => schedule.Name).ToList();
        recurring.Should().BeEquivalentTo("IdleDraftCheckpoint", "DeliveryDispatch", "DeliveryReconciliation", "DeliveryRetention");
        policies.For(ReportingFlatten).Should().Be(TunedReporting);
        plan.GroupCaps[WebHook].Should().Be(4);
        plan.GroupCaps[ReportingFlatten].Should().Be(2);
        threads.Should().Be(plan.PoolSize + recurring.Count + 1);
    }

    [Fact]
    public async Task WebHost_with_its_shipped_settings_runs_webhook_and_reporting_jobs_as_tuned()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartedHostAsync(fixture, ReportingOn, ct);

        // Act
        var policies = host.Services.GetRequiredService<JobTypePolicies>();

        // Assert — the shipped appsettings set the general job settings, but none that replaces a tuned value.
        host.Services.GetRequiredService<IConfiguration>().GetSection("Endatix:BackgroundJobs:IdleWaitTimeSeconds")
            .Value.Should().NotBeNull("the shipped appsettings must have been loaded");
        policies.For(WebHook).Should().Be(TunedWebHook);
        policies.For(ReportingFlatten).Should().Be(TunedReporting);
    }

    [Fact]
    public async Task A_global_job_setting_the_host_configures_applies_to_the_tuned_job_types()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartedHostAsync(
            fixture,
            builder =>
            {
                ReportingOn(builder);
                builder.UseSetting("Endatix:BackgroundJobs:RetentionDays", "30");
            },
            ct);

        // Act
        var policies = host.Services.GetRequiredService<JobTypePolicies>();

        // Assert — the configured key replaces the declared retention; every other setting stays as declared.
        policies.For(WebHook).Should().Be(TunedWebHook with { Retention = TimeSpan.FromDays(30) });
        policies.For(ReportingFlatten).Should().Be(TunedReporting with { Retention = TimeSpan.FromDays(30) });
    }

    // The full web host with Reporting on and no appsettings file, so nothing configures a job type.
    private static Task<HostOnItsDatabase> HostWithoutJobSettingsAsync(
        DbIntegrationFixture fixture,
        Action<IServiceCollection> configureServices,
        CancellationToken cancellationToken) =>
        StartedHostAsync(
            fixture,
            builder =>
            {
                ReportingOn(builder);
                builder.ConfigureAppConfiguration((_, configuration) => RemoveAppSettingsFiles(configuration));
                builder.ConfigureTestServices(configureServices);
            },
            cancellationToken);

    // A start that fails returns no host to dispose, so it drops its database here. The factory needs no disposal then:
    // it keeps a host only once the host has started, and the application's own app.Run() disposes one that did not.
    private static async Task<HostOnItsDatabase> StartedHostAsync(
        DbIntegrationFixture fixture,
        Action<IWebHostBuilder> configure,
        CancellationToken cancellationToken)
    {
        var database = await JobsTestDatabase.CreateAsync(fixture, cancellationToken);
        var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider)
            .WithWebHostBuilder(configure);

        // Reading the services builds and starts the host, and with it the migrations; the scheduler waits in standby.
        return await FailedHostStart.DisposeOnFailureAsync(
            () =>
            {
                _ = factory.Services;
                return Task.FromResult(new HostOnItsDatabase(factory, database));
            },
            database.DisposeAsync);
    }

    private static void ReportingOn(IWebHostBuilder builder) =>
        builder.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");

    private static void RemoveAppSettingsFiles(IConfigurationBuilder configuration)
    {
        var appSettings = configuration.Sources.OfType<JsonConfigurationSource>()
            .Where(source => source.Path?.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();
        foreach (var source in appSettings)
        {
            configuration.Sources.Remove(source);
        }
    }

    private static void ReplaceWebHookHandler(IServiceCollection services, NamedProbeRuns runs)
    {
        var webHookHandlers = services.Where(IsWebHookHandler).ToList();
        foreach (var descriptor in webHookHandlers)
        {
            services.Remove(descriptor);
        }

        services.AddBackgroundJobHandler(WebHook, _ => new NamedProbeHandler(WebHook, runs));
    }

    private static bool IsWebHookHandler(ServiceDescriptor descriptor) =>
        descriptor.ServiceType == typeof(IBackgroundJobHandler)
        && (descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType)
            == typeof(WebHookDeliveryJobHandler);

    private sealed class HostOnItsDatabase(WebApplicationFactory<EndatixWebHost::Program> factory, JobsTestDatabase database)
        : IAsyncDisposable
    {
        public IServiceProvider Services => factory.Services;

        public JobsTestDatabase Database => database;

        public ValueTask DisposeAsync() => DisposalFailures.DisposeHostThenDatabaseAsync(factory, database);
    }

    private static async Task<IReadOnlyList<long>> EnqueueAsync(
        IServiceProvider services,
        IReadOnlyList<BackgroundJobRequest> requests,
        CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IBackgroundJobQueue>()
            .EnqueueManyAsync(requests, cancellationToken);
    }
}
