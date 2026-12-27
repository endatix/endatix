using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests;

/// <summary>
/// An API host, composed by <c>ConfigureEndatixApi()</c>, serves the API and enqueues jobs but runs none and relays no
/// outbox row, whatever its settings say: a jobs host does both. It migrates every schema but <c>jobs</c>, so a jobs host
/// has to migrate that one before an API host can start. Each test runs on a database of its own.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class ApiHostFlowTests(DbIntegrationFixture fixture)
{
    private const string JOBS_RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";
    private const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";
    private const string SEED_PASSWORD = "Password123!";
    private const int PENDING = 0;
    private const int SENT = 1;

    // Three polls of the relay and of the scheduler, each set to one second: long enough for either to have acted.
    private static readonly TimeSpan _quietPeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan _jobPatience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _relayPatience = TimeSpan.FromSeconds(15);

    // Long enough for the jobs host to be up before the time, so a job run early would show.
    private static readonly TimeSpan _runAtDelay = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task Api_host_serves_the_product_api_and_health()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await MigrateJobsSchemaAsync(database, ct);
        await using var apiHost = await RoleHost.StartApiAsync(database, ct);
        using var client = apiHost.CreateClient();

        // Act
        var forms = await client.GetAsync(new Uri("/api/forms", UriKind.Relative), ct);
        var alive = await client.GetAsync(new Uri("/alive", UriKind.Relative), ct);
        var ready = await client.GetAsync(new Uri("/ready", UriKind.Relative), ct);

        // Assert
        forms.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the endpoint is mapped and asks for a signed-in user");
        alive.StatusCode.Should().Be(HttpStatusCode.OK);
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Api_host_leaves_a_completed_submissions_outbox_rows_and_its_jobs_to_a_jobs_host()
    {
        // Arrange — the API host has a handler for the probe job, so it could run one if it ran jobs.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await MigrateJobsSchemaAsync(database, ct);
        var apiHostRuns = new ProbeInvocations();
        await using var apiHost = await RoleHost.StartApiAsync(database, ct, new RoleHostSetup { ConfigureServices = services => services.AddProbe(apiHostRuns) });
        using var admin = await TenantAdminAsync(apiHost, ct);

        // Act
        await CompleteSubmissionAsync(admin, await CreateEnabledFormAsync(admin, ct), ct);
        var jobId = await EnqueueProbeAsync(apiHost, ct);
        await Task.Delay(_quietPeriod, ct);
        var statusesOnApiHostAlone = await ReadMessageStatusesAsync(database, ct);
        var jobOnApiHostAlone = await database.ReadJobAsync(jobId, ct);

        var jobsHostRuns = new ProbeInvocations();
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { ConfigureServices = services => services.AddProbe(jobsHostRuns) });
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.Completed, _jobPatience), ct);
        var relayed = await JobsTestWait.UntilAsync(
            async () => (await ReadMessageStatusesAsync(database, ct)).All(status => status == SENT),
            _relayPatience,
            ct);

        // Assert
        statusesOnApiHostAlone.Should().NotBeEmpty().And.OnlyContain(status => status == PENDING);
        jobOnApiHostAlone!.Status.Should().Be(JobStatus.Pending);
        apiHostRuns.CountFor(jobId).Should().Be(0);
        row.Status.Should().Be(JobStatus.Completed);
        jobsHostRuns.CountFor(jobId).Should().Be(1);
        relayed.Should().BeTrue("the jobs host relays the rows the API host captured");
    }

    [Fact]
    public async Task Api_host_enqueues_a_job_with_a_run_at_time_that_a_jobs_host_runs_at_that_time()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await MigrateJobsSchemaAsync(database, ct);
        var apiHostRuns = new ProbeInvocations();
        await using var apiHost = await RoleHost.StartApiAsync(database, ct, new RoleHostSetup { ConfigureServices = services => services.AddProbe(apiHostRuns) });
        var jobsHostRuns = new ProbeInvocations();
        var runAt = DateTimeOffset.UtcNow.Add(_runAtDelay);

        // Act
        var jobId = await EnqueueProbeAsync(apiHost, BackgroundJobRequest.Create(new ProbePayload(), 1) with { RunAt = runAt }, ct);
        var trigger = await database.ReadTriggerAsync(jobId, ct);
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { ConfigureServices = services => services.AddProbe(jobsHostRuns) });
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.Completed, _jobPatience), ct);

        // Assert — the API host stored the wake-up with the row, so the jobs host needed nothing more to run it then.
        trigger!.NextFireTime.Should().BeCloseTo(runAt.UtcDateTime, TimeSpan.FromMilliseconds(1));
        row.StartedAt.Should().BeOnOrAfter(runAt.UtcDateTime.AddSeconds(-1));
        apiHostRuns.CountFor(jobId).Should().Be(0);
        jobsHostRuns.CountFor(jobId).Should().Be(1);
    }

    [Fact]
    public async Task Api_host_set_to_run_jobs_and_relay_still_does_neither_and_warns_once_per_setting()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await MigrateJobsSchemaAsync(database, ct);
        var runs = new ProbeInvocations();
        await using var apiHost = await RoleHost.StartApiAsync(database, ct, new RoleHostSetup
        {
            Settings = new Dictionary<string, string?>
            {
                [JOBS_RUN_IN_PROCESS_KEY] = "true",
                [RELAY_RUN_IN_PROCESS_KEY] = "true",
            },
            ConfigureServices = services => services.AddProbe(runs),
        });
        using var admin = await TenantAdminAsync(apiHost, ct);

        // Act
        await CompleteSubmissionAsync(admin, await CreateEnabledFormAsync(admin, ct), ct);
        var jobId = await EnqueueProbeAsync(apiHost, ct);
        await Task.Delay(_quietPeriod, ct);

        // Assert
        (await ReadMessageStatusesAsync(database, ct)).Should().NotBeEmpty().And.OnlyContain(status => status == PENDING);
        (await database.ReadJobAsync(jobId, ct))!.Status.Should().Be(JobStatus.Pending);
        runs.CountFor(jobId).Should().Be(0);
        ApiHostWarningsNaming(apiHost, JOBS_RUN_IN_PROCESS_KEY).Should().Be(1);
        ApiHostWarningsNaming(apiHost, RELAY_RUN_IN_PROCESS_KEY).Should().Be(1);
    }

    [Fact]
    public async Task Api_host_on_a_database_without_the_jobs_schema_migrates_every_other_schema_and_refuses_to_start()
    {
        // Arrange — no jobs host has run; the modules with a schema of their own are on.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var everyModuleOn = new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:PersonalizationModule"] = "true",
            ["Endatix:FeatureFlags:ReportingModule"] = "true",
        };

        // Act
        var start = async () => await RoleHost.StartApiAsync(database, ct, new RoleHostSetup { Settings = everyModuleOn });

        // Assert — the scheduler that enqueues jobs needs the tables the jobs host owns.
        await start.Should().ThrowAsync<Exception>().WithMessage("*schema validation failed*");
        (await TablesInAsync(database, "jobs", ct)).Should().Be(0);
        (await TablesInAsync(database, "identity", ct)).Should().BePositive();
        (await MigratedSchemasAsync(database, ct)).Should().BeEquivalentTo([AppSchema(database), "audience", "reporting"]);
    }

    // The jobs schema belongs to the jobs host.
    private static async Task MigrateJobsSchemaAsync(JobsTestDatabase database, CancellationToken ct)
    {
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct);
    }

    private static async Task<HttpClient> TenantAdminAsync(RoleHost apiHost, CancellationToken ct)
    {
        var seed = new IntegrationSeedBuilder(apiHost.Services);
        var options = IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD, ResetDatabase = false };
        var world = new IntegrationTestWorld
        {
            Services = apiHost.Services,
            Seed = seed,
            SeedResult = await seed.SeedStandardAsync(options.SeedOptions! with { DefaultPassword = SEED_PASSWORD }, cancellationToken: ct),
            CreateClientFactory = apiHost.CreateClient,
            Options = options,
        };
        return await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
    }

    private static async Task<string> CreateEnabledFormAsync(HttpClient admin, CancellationToken ct)
    {
        using var response = await admin.PostAsJsonAsync(
            "/api/forms",
            new
            {
                name = $"api-host-form-{Guid.NewGuid():N}",
                isEnabled = true,
                formDefinitionJsonData = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q1"}]}]}""",
            },
            ct);
        response.EnsureSuccessStatusCode();
        await admin.PublishInPlaceAsync(response, ct);
        var form = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return form.GetProperty("id").GetString()!;
    }

    private static async Task CompleteSubmissionAsync(HttpClient admin, string formId, CancellationToken ct)
    {
        using var response = await admin.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions/onbehalf",
            new { isComplete = true, jsonData = """{"q1":"answer"}""", currentPage = 0 },
            ct);
        response.EnsureSuccessStatusCode();
    }

    private static Task<long> EnqueueProbeAsync(RoleHost apiHost, CancellationToken ct) =>
        EnqueueProbeAsync(apiHost, BackgroundJobRequest.Create(new ProbePayload(), 1), ct);

    private static async Task<long> EnqueueProbeAsync(RoleHost apiHost, BackgroundJobRequest request, CancellationToken ct)
    {
        await using var scope = apiHost.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IBackgroundJobQueue>().EnqueueAsync(request, ct);
    }

    private static Task<List<int>> ReadMessageStatusesAsync(JobsTestDatabase database, CancellationToken ct) =>
        database.QueryAsync("""SELECT "Status" FROM "OutboxMessages" """, reader => reader.GetInt32(0), ct);

    private static Task<long> TablesInAsync(JobsTestDatabase database, string schema, CancellationToken ct) =>
        database.CountAsync($"SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = '{schema}'", ct);

    // A module context records its migrations in its own schema; the app and identity contexts record theirs in the
    // provider's default schema.
    private static async Task<List<string>> MigratedSchemasAsync(JobsTestDatabase database, CancellationToken ct) =>
        await database.QueryAsync(
            """SELECT TABLE_SCHEMA FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = '__EFMigrationsHistory'""",
            reader => reader.GetString(0),
            ct);

    private static string AppSchema(JobsTestDatabase database) =>
        database.Provider == TestDatabaseProvider.SqlServer ? "dbo" : "public";

    private static int ApiHostWarningsNaming(RoleHost host, string key) =>
        host.Logs.Entries.Count(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(key, StringComparison.Ordinal)
            && entry.Message.Contains("on an API host", StringComparison.Ordinal));
}
