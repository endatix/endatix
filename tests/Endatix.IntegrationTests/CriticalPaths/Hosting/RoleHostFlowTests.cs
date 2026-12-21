extern alias EndatixWebHost;

using System.Net;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.IntegrationTests;

/// <summary>
/// A jobs host, composed by <c>ConfigureEndatixJobs()</c>, runs jobs and relays the outbox into them beside a combined
/// host on one database, serves only health probes, needs no signing key and migrates only the <c>jobs</c> schema.
/// Each test runs on a database of its own.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class RoleHostFlowTests(DbIntegrationFixture fixture)
{
    private const string JOBS_RUN_IN_PROCESS_KEY = "Endatix:BackgroundJobs:RunInProcess";
    private const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";
    private const int SENT = 1;
    private const string EMPTY_PAYLOAD = "{}";
    private const long MESSAGE_ID = 41;

    private static readonly TimeSpan _jobPatience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _relayPatience = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Jobs_host_runs_a_job_the_combined_host_enqueued()
    {
        // Arrange — the combined host's scheduler is built but never started, so only the jobs host can run the job.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        await using var combined = StartCombinedHost(factory, services => services.AddProbe(new ProbeInvocations()));
        var jobsHostRuns = new ProbeInvocations();
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { ConfigureServices = services => services.AddProbe(jobsHostRuns) });

        // Act
        long id;
        await using (var scope = combined.Services.CreateAsyncScope())
        {
            id = await scope.ServiceProvider.GetRequiredService<IBackgroundJobQueue>()
                .EnqueueAsync(BackgroundJobRequest.Create(new ProbePayload(), 1), ct);
        }

        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(id, JobStatus.Completed, _jobPatience), ct);

        // Assert
        row.Status.Should().Be(JobStatus.Completed);
        jobsHostRuns.CountFor(id).Should().Be(1);
    }

    [Fact]
    public async Task Jobs_host_serves_health_but_no_product_endpoint()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct);
        using var client = jobsHost.CreateClient();

        // Act
        var forms = await client.GetAsync(new Uri("/api/forms", UriKind.Relative), ct);
        var alive = await client.GetAsync(new Uri("/alive", UriKind.Relative), ct);
        var ready = await client.GetAsync(new Uri("/ready", UriKind.Relative), ct);
        var health = await client.GetAsync(new Uri("/health", UriKind.Relative), ct);
        var healthDetail = await client.GetAsync(new Uri("/health/detail", UriKind.Relative), ct);
        var healthUi = await client.GetAsync(new Uri("/health/ui", UriKind.Relative), ct);

        // Assert
        forms.StatusCode.Should().Be(HttpStatusCode.NotFound);
        alive.StatusCode.Should().Be(HttpStatusCode.OK);
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
        health.StatusCode.Should().Be(HttpStatusCode.NotFound, "the health report would be served in cleartext");
        healthDetail.StatusCode.Should().Be(HttpStatusCode.NotFound, "the detail view would be served in cleartext");
        healthUi.StatusCode.Should().Be(HttpStatusCode.NotFound, "the health page would be served in cleartext");
    }

    [Fact]
    public async Task Jobs_host_turns_a_pending_outbox_row_into_one_job_per_subscriber()
    {
        // Arrange — the combined host migrates the app schema and its relay is off, so only the jobs host relays.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        await using var combined = StartCombinedHost(factory, _ => { });
        await InsertPendingMessageAsync(database, ct);

        // Act
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { ConfigureServices = SubscribeTwice });
        var relayed = await JobsTestWait.UntilAsync(
            async () => await ReadMessageStatusAsync(database, ct) == SENT,
            _relayPatience,
            ct);

        // Assert
        relayed.Should().BeTrue("the jobs host relays pending outbox rows");
        var jobTypes = await database.QueryAsync(
            """SELECT "JobType" FROM jobs."BackgroundJobs" ORDER BY "JobType" """,
            reader => reader.GetString(0),
            ct);
        jobTypes.Should().Equal(FirstSubscriberPayload.JobType, SecondSubscriberPayload.JobType);
    }

    [Fact]
    public async Task Jobs_host_without_a_jwt_key_is_ready_and_runs_a_job()
    {
        // Arrange — the jobs host signs no session, so it is configured without the JWT key, outside Development.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var runs = new ProbeInvocations();
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { ConfigureServices = services => services.AddProbe(runs) });
        using var client = jobsHost.CreateClient();

        // Act
        var ready = await client.GetAsync(new Uri("/ready", UriKind.Relative), ct);
        var row = await EnqueueAndAwaitCompletionAsync(jobsHost, database, ct);

        // Assert
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
        row.Status.Should().Be(JobStatus.Completed);
        runs.CountFor(row.Id).Should().Be(1);
    }

    [Fact]
    public async Task Jobs_host_without_the_submission_key_refuses_to_start()
    {
        // Arrange — the jobs host runs the publication checks, which sign review tokens with the submission key.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var noSubmissionKey = new Dictionary<string, string?> { [RoleHost.SUBMISSION_KEY_SETTING] = null };

        // Act
        var start = async () => await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { Settings = noSubmissionKey });

        // Assert
        await start.Should().ThrowAsync<OptionsValidationException>().WithMessage("*Endatix__Submissions__AccessTokenSigningKey*");
    }

    [Fact]
    public async Task Jobs_host_alone_migrates_only_the_jobs_schema()
    {
        // Arrange — the modules that own a schema of their own are on, so their migrations would run if the host kept them.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var everyModuleOn = new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:PersonalizationModule"] = "true",
            ["Endatix:FeatureFlags:ReportingModule"] = "true",
        };

        // Act
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { Settings = everyModuleOn });

        // Assert
        List<string> chain;
        await using (var scope = jobsHost.Services.CreateAsyncScope())
        {
            chain = scope.ServiceProvider.GetRequiredService<IJobsDbContext>().Database.GetMigrations().ToList();
        }

        var applied = await database.QueryAsync(
            """SELECT "MigrationId" FROM jobs."__EFMigrationsHistory" ORDER BY "MigrationId" """,
            reader => reader.GetString(0),
            ct);
        applied.Should().NotBeEmpty().And.Equal(chain);
        var tablesOutsideJobs = await database.CountAsync(
            """
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA NOT IN ('jobs', 'pg_catalog', 'information_schema')
            """,
            ct);
        tablesOutsideJobs.Should().Be(0, "only the jobs schema is migrated, so the app schema is untouched");
    }

    [Fact]
    public async Task Jobs_host_with_auto_migrations_off_creates_no_table_and_refuses_to_start_without_its_schema()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var migrationsOff = new Dictionary<string, string?> { ["Endatix:Data:EnableAutoMigrations"] = "false" };

        // Act
        var start = async () => await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup { Settings = migrationsOff });

        // Assert
        await start.Should().ThrowAsync<Exception>().WithMessage("*schema validation failed*");
        var tables = await database.CountAsync(
            """
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA NOT IN ('pg_catalog', 'information_schema', 'sys')
            """,
            ct);
        tables.Should().Be(0, "the host leaves the schema to whoever runs the migrations");
    }

    [Fact]
    public async Task Jobs_host_set_not_to_run_jobs_or_relay_still_does_both_and_warns_once_per_setting()
    {
        // Arrange — the combined host migrates the app schema the relay reads; its own relay and scheduler are off.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var factory = new EndatixWebApplicationFactory(database.ConnectionString, database.Provider);
        await using var combined = StartCombinedHost(factory, _ => { });
        await InsertPendingMessageAsync(database, ct);
        var runs = new ProbeInvocations();
        await using var jobsHost = await RoleHost.StartJobsAsync(database, ct, new RoleHostSetup
        {
            Settings = new Dictionary<string, string?>
            {
                [JOBS_RUN_IN_PROCESS_KEY] = "false",
                [RELAY_RUN_IN_PROCESS_KEY] = "false",
            },
            ConfigureServices = services =>
            {
                services.AddProbe(runs);
                SubscribeTwice(services);
            },
        });

        // Act
        var row = await EnqueueAndAwaitCompletionAsync(jobsHost, database, ct);
        var relayed = await JobsTestWait.UntilAsync(
            async () => await ReadMessageStatusAsync(database, ct) == SENT,
            _relayPatience,
            ct);

        // Assert
        row.Status.Should().Be(JobStatus.Completed);
        runs.CountFor(row.Id).Should().Be(1);
        relayed.Should().BeTrue("the jobs host relays whatever the relay setting says");
        WarningsNaming(jobsHost, JOBS_RUN_IN_PROCESS_KEY).Should().Be(1);
        WarningsNaming(jobsHost, RELAY_RUN_IN_PROCESS_KEY).Should().Be(1);
    }

    private static int WarningsNaming(RoleHost jobsHost, string key) =>
        jobsHost.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(key, StringComparison.Ordinal));

    // Reading the services builds and starts the host, and with it the migrations of every schema.
    private static WebApplicationFactory<EndatixWebHost::Program> StartCombinedHost(
        WebApplicationFactory<EndatixWebHost::Program> factory,
        Action<IServiceCollection> configureServices)
    {
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(configureServices));
        _ = host.Services;
        return host;
    }

    private static async Task<JobRow> EnqueueAndAwaitCompletionAsync(
        RoleHost jobsHost,
        JobsTestDatabase database,
        CancellationToken ct)
    {
        long id;
        await using (var scope = jobsHost.Services.CreateAsyncScope())
        {
            id = await scope.ServiceProvider.GetRequiredService<IBackgroundJobQueue>()
                .EnqueueAsync(BackgroundJobRequest.Create(new ProbePayload(), 1), ct);
        }

        return await database.WaitForStatusAsync(new ExpectedJobStatus(id, JobStatus.Completed, _jobPatience), ct);
    }

    // The time is bound in UTC, which the columns hold. A quoted boolean literal reads the same on both providers.
    private static Task InsertPendingMessageAsync(JobsTestDatabase database, CancellationToken ct) =>
        database.ExecuteAsync(
            $"""
             INSERT INTO "OutboxMessages" ("Id", "EventType", "Payload", "TenantId", "OccurredAt", "SchemaVersion", "Status", "Attempts", "CreatedAt", "IsDeleted")
             VALUES ({MESSAGE_ID}, '{SubscribedEvent.EVENT_TYPE}', '{EMPTY_PAYLOAD}', 5, @now, 1, 0, 0, @now, 'false')
             """,
            new Dictionary<string, object> { ["@now"] = DateTime.UtcNow },
            ct);

    private static async Task<int> ReadMessageStatusAsync(JobsTestDatabase database, CancellationToken ct) =>
        (await database.QueryAsync(
            $"""SELECT "Status" FROM "OutboxMessages" WHERE "Id" = {MESSAGE_ID}""",
            reader => reader.GetInt32(0),
            ct)).Single();

    private static void SubscribeTwice(IServiceCollection services)
    {
        services.AddOutboxJobSubscription(SubscribedEvent.EVENT_TYPE, message => new FirstSubscriberPayload(message.Id));
        services.AddOutboxJobSubscription(SubscribedEvent.EVENT_TYPE, message => new SecondSubscriberPayload(message.Id));
    }

    private static class SubscribedEvent
    {
        public const string EVENT_TYPE = "role.host.happened";
    }

    internal sealed record FirstSubscriberPayload(long OutboxMessageId) : IBackgroundJobPayload
    {
        public static string JobType => "RoleHostFirst";
    }

    internal sealed record SecondSubscriberPayload(long OutboxMessageId) : IBackgroundJobPayload
    {
        public static string JobType => "RoleHostSecond";
    }
}
