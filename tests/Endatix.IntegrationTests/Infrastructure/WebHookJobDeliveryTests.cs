using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Webhooks delivered as jobs, one per endpoint, to a stub receiver: each endpoint retries and dead-letters on
/// its own.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class WebHookJobDeliveryTests(DbIntegrationFixture fixture)
{
    private const long MissingFormId = 424242;

    // The one test host whose relay polls on Endatix:Outbox:PollIntervalSeconds, so the config-bound interval stays covered.
    [Fact]
    public async Task Running_relay_polls_on_the_configured_interval()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await FanOutHost.StartAsync(
            fixture, PrivateTargetsSetup with { OutboxPolling = OutboxPolling.Configured, RunsBackgroundWork = true }, ct);
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-configured-poll", Config(receiver.UrlFor("a"))), ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(505, "submission.completed", tenantId, SubmissionPayload(tenantId, MissingFormId)), ct);
        var sent = await host.WaitForMessageAsync(505, message => message.Status == 1, ct);

        // Assert
        sent.Should().BeTrue();
        LoggedSubSecondPoll(host).Should().BeFalse();
    }

    [Fact]
    public async Task Completed_submission_through_the_API_posts_its_webhook_once_through_a_job()
    {
        // Arrange — the host's default delivery settings, apart from letting the stub receiver's loopback address in.
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartHostAsync(ct);
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-api-submit", Config(receiver.UrlFor("a"))), ct);
        var formId = await SeedPublishedFormAsync(host, tenantId, ct);
        using var respondent = host.CreateClient();

        // Act
        using var response = await respondent.PostAsJsonAsync(
            $"/api/forms/{formId}/submissions",
            new { isComplete = true, jsonData = """{"q":"a"}""", currentPage = 0 },
            ct);
        await host.DeliverOutboxAsync(ct);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        receiver.CountFor("a").Should().Be(1);
        (await WebHookJobsAsync(host, ct)).Should().ContainSingle().Which.Status.Should().Be((int)JobStatus.Completed);
    }

    [Fact]
    public async Task Each_endpoint_gets_its_own_job()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartHostAsync(ct);
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-endpoints", Config(receiver.UrlFor("a"), receiver.UrlFor("b"), receiver.UrlFor("c"))), ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(500, "submission.completed", tenantId, SubmissionPayload(tenantId, MissingFormId)), ct);
        await host.DeliverOutboxAsync(ct);

        // Assert
        var jobs = await WebHookJobsAsync(host, ct);
        jobs.Should().HaveCount(3);
        jobs.Should().OnlyContain(job => !job.PayloadJson.Contains("http") && !job.DedupKey.Contains("http"));
        foreach (var job in jobs)
        {
            using var payload = JsonDocument.Parse(job.PayloadJson);
            payload.RootElement.EnumerateObject().Select(property => property.Name)
                .Should().BeEquivalentTo("outboxMessageId", "endpointKey");
        }
    }

    [Fact]
    public async Task Dead_endpoint_does_not_affect_healthy_ones()
    {
        // Arrange — endpoint B always answers 503.
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartHostAsync(ct);
        var urlA = receiver.UrlFor("a");
        var urlB = receiver.UrlFor("b", HttpStatusCode.ServiceUnavailable);
        var urlC = receiver.UrlFor("c");
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-dead-endpoint", Config(urlA, urlB, urlC)), ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(501, "submission.completed", tenantId, SubmissionPayload(tenantId, MissingFormId)), ct);
        var delivery = await Record.ExceptionAsync(() => host.DeliverOutboxAsync(ct));

        // Assert
        delivery.Should().BeOfType<InvalidOperationException>();
        var jobs = (await WebHookJobsAsync(host, ct)).ToDictionary(job => job.DedupKey.Split(':')[1]);
        jobs[WebHookEndpointKey.Of(urlA)].Should().Match<WebHookJob>(job => job.Status == 3);
        jobs[WebHookEndpointKey.Of(urlC)].Should().Match<WebHookJob>(job => job.Status == 3);
        jobs[WebHookEndpointKey.Of(urlB)].Should().Match<WebHookJob>(job => job.Status == 5 && job.AttemptCount == 8);
        receiver.CountFor("a").Should().Be(1);
        receiver.CountFor("c").Should().Be(1);
        receiver.CountFor("b").Should().Be(8);
        receiver.Received.Should().OnlyContain(request => request.HookId == "501");
    }

    [Fact]
    public async Task Disabled_event_creates_no_webhook_jobs()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartHostAsync(ct);
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-disabled", Config([receiver.UrlFor("a")], isEnabled: false)), ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(502, "submission.completed", tenantId, SubmissionPayload(tenantId, MissingFormId)), ct);
        await host.DeliverOutboxAsync(ct);

        // Assert
        (await WebHookJobsAsync(host, ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Form_config_overrides_tenant_config()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartHostAsync(ct);
        var tenantUrl = receiver.UrlFor("tenant");
        var formUrl = receiver.UrlFor("form");
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-form-config", Config(tenantUrl)), ct);
        var formId = await SeedFormAsync(host, new FormSeed(tenantId, Config(formUrl)), ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(503, "submission.completed", tenantId, SubmissionPayload(tenantId, formId)), ct);
        await host.DeliverOutboxAsync(ct);

        // Assert — on the engine's code seam, which this host polls on, the relay warns that it polls under a second.
        var jobs = await WebHookJobsAsync(host, ct);
        jobs.Should().ContainSingle().Which.DedupKey.Should().Be($"503:{WebHookEndpointKey.Of(formUrl)}");
        LoggedSubSecondPoll(host).Should().BeTrue();
    }

    [Fact]
    public async Task Submission_webhook_body_carries_isTestSubmission_beside_the_existing_fields()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartHostAsync(ct);
        var tenantId = await SeedTenantAsync(host, new TenantSeed("webhook-test-flag", Config(receiver.UrlFor("a"))), ct);
        var submission = Submission.Create(new SubmissionCreateArgs(
            TenantId: tenantId,
            FormId: MissingFormId,
            FormDefinitionId: 1,
            JsonData: """{"q1":"a"}""",
            IsComplete: true,
            IsTestSubmission: true));
        submission.Id = 77;
        var captured = new OutboxIntegrationEventDispatcher().Capture([submission])
            .Single(row => row.EventType == SubmissionLifecycleEvent.EventTypes.Completed);

        // Act
        await host.InsertMessageAsync(new OutboxRow(504, captured.EventType, tenantId, captured.Payload), ct);
        await host.DeliverOutboxAsync(ct);

        // Assert
        receiver.CountFor("a").Should().Be(1);
        using var body = JsonDocument.Parse(receiver.Received.Single().Body);
        body.RootElement.GetProperty("eventName").GetString().Should().Be("submission_completed");
        var payload = body.RootElement.GetProperty("payload");
        payload.GetProperty("isTestSubmission").GetBoolean().Should().BeTrue();
        payload.GetProperty("submissionId").GetString().Should().Be("77");
        payload.GetProperty("formId").GetString().Should().Be(MissingFormId.ToString(CultureInfo.InvariantCulture));
        payload.GetProperty("jsonData").GetString().Should().Be("""{"q1":"a"}""");
        payload.GetProperty("isComplete").GetBoolean().Should().BeTrue();
    }

    private Task<FanOutHost> StartHostAsync(CancellationToken ct) => FanOutHost.StartAsync(fixture, PrivateTargetsSetup, ct);

    private static FanOutHostSetup PrivateTargetsSetup => new(_ => { })
    {
        Settings = new Dictionary<string, string?> { [StubWebHookReceiver.AllowPrivateNetworkTargetsSetting] = "true" },
    };

    private static async Task<long> SeedTenantAsync(FanOutHost host, TenantSeed seed, CancellationToken ct)
    {
        var tenantId = await new IntegrationSeedBuilder(host.Services).SeedTenantAsync(seed.Name, cancellationToken: ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.Set<TenantSettings>().IgnoreQueryFilters().FirstOrDefaultAsync(row => row.TenantId == tenantId, ct);
        if (settings is null)
        {
            db.Set<TenantSettings>().Add(new TenantSettings(tenantId, webHookSettingsJson: seed.WebHookConfig));
        }
        else
        {
            settings.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(seed.WebHookConfig)!);
        }

        await db.SaveChangesAsync(ct);
        return tenantId;
    }

    private static async Task<long> SeedFormAsync(FanOutHost host, FormSeed seed, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = Form.Create(new FormCreateArgs(TenantId: seed.TenantId, Name: "webhook form", WebHookSettingsJson: seed.WebHookConfig));
        db.Forms.Add(form);
        await db.SaveChangesAsync(ct);
        return form.Id;
    }

    private static async Task<long> SeedPublishedFormAsync(FanOutHost host, long tenantId, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = Form.Create(new FormCreateArgs(TenantId: tenantId, Name: "webhook form", IsEnabled: true, IsPublic: true));
        db.Forms.Add(form);
        await db.SaveChangesAsync(ct);
        form.AddFormDefinition(new FormDefinition(
            tenantId, isDraft: false, jsonData: """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q"}]}]}"""));
        await db.SaveChangesAsync(ct);
        return form.Id;
    }

    private static string Config(params string[] urls) => Config(urls, isEnabled: true);

    private static string Config(string[] urls, bool isEnabled) =>
        JsonSerializer.Serialize(new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                ["SubmissionCompleted"] = new()
                {
                    IsEnabled = isEnabled,
                    WebHookEndpoints = [.. urls.Select(url => new WebHookEndpointConfig { Url = url })],
                },
            },
        });

    private static string SubmissionPayload(long tenantId, long formId) =>
        $$"""{"formId":"{{formId}}","submissionId":"77","tenantId":"{{tenantId}}"}""";

    private static bool LoggedSubSecondPoll(FanOutHost host) =>
        host.Logs.Entries.Any(entry => entry.Message.Contains("poll interval is 50 ms, under a second"));

    private static Task<List<WebHookJob>> WebHookJobsAsync(FanOutHost host, CancellationToken ct) =>
        host.Database.QueryAsync(
            """SELECT "PayloadJson", "DedupKey", "Status", "AttemptCount" FROM jobs."BackgroundJobs" WHERE "JobType" = 'WebHookDelivery'""",
            reader => new WebHookJob(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)),
            ct);

    private sealed record TenantSeed(string Name, string WebHookConfig);

    private sealed record FormSeed(long TenantId, string WebHookConfig);

    private sealed record WebHookJob(string PayloadJson, string DedupKey, int Status, int AttemptCount);
}
