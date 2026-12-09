using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Integrations.Slack;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A respondent completes a public form while the tenant has Slack on: the submit does not wait for Slack, and the
/// post reaches a stub Slack once, from the relay inline or from a job that retries.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class SlackDeliveryTests(DbIntegrationFixture fixture)
{
    private const string SlackOn =
        """{"Active":true,"Token":"xoxb-test","ChannelId":"C1","EndatixHubBaseUrl":"https://hub.test"}""";

    private const string SlackOff =
        """{"Active":false,"Token":"xoxb-test","ChannelId":"C1","EndatixHubBaseUrl":"https://hub.test"}""";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Completing_a_submission_does_not_wait_for_a_Slack_that_never_answers()
    {
        // Arrange — a first, incomplete submission warms the request path, so the timed one measures the completion.
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack(StubSlack.Hang);
        await using var host = await StartAsync(new SlackHost(DeliverToJobQueue: false, slack), ct);
        var formId = await SeedFormAsync(host, new TenantSeed(SlackOn), ct);
        using var respondent = host.CreateClient();
        (await SubmitAsync(respondent, new Submit(formId, IsComplete: false), ct)).Should().Be(HttpStatusCode.Created);

        // Act
        var elapsed = Stopwatch.StartNew();
        var status = await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        elapsed.Stop();

        // Assert
        status.Should().Be(HttpStatusCode.Created);
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        (await JobsTestWait.UntilAsync(() => Task.FromResult(slack.Calls == 1), Patience, ct)).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Slack_gets_exactly_one_post_for_a_completed_submission(bool deliverToJobQueue)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack();
        await using var host = await StartAsync(new SlackHost(deliverToJobQueue, slack), ct);
        var formId = await SeedFormAsync(host, new TenantSeed(SlackOn), ct);
        using var respondent = host.CreateClient();

        // Act
        await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        var posted = await JobsTestWait.UntilAsync(() => Task.FromResult(slack.Calls == 1), Patience, ct);
        await WaitForCompletedEventSentAsync(host, ct);
        if (deliverToJobQueue)
        {
            (await JobsTestWait.UntilAsync(
                async () => (await SlackJobsAsync(host, ct)).Any(job => job.Status == (int)JobStatus.Completed), Patience, ct))
                .Should().BeTrue();
        }

        // Assert
        posted.Should().BeTrue();
        slack.Calls.Should().Be(1);
        var post = slack.Posts.Single();
        post.Authorization.Should().Be("Bearer xoxb-test");
        using var body = JsonDocument.Parse(post.Body);
        body.RootElement.GetProperty("channel").GetString().Should().Be("C1");
        body.RootElement.GetProperty("text").GetString().Should().StartWith($":page_with_curl: <https://hub.test/forms/{formId}/submissions/");
    }

    [Fact]
    public async Task Queued_post_that_Slack_answers_503_once_is_retried_and_posted_once()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack(StubSlack.Answer(HttpStatusCode.ServiceUnavailable));
        await using var host = await StartAsync(new SlackHost(DeliverToJobQueue: true, slack), ct);
        var formId = await SeedFormAsync(host, new TenantSeed(SlackOn), ct);
        using var respondent = host.CreateClient();

        // Act
        await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        var completed = await JobsTestWait.UntilAsync(
            async () => (await SlackJobsAsync(host, ct)).Any(job => job.Status == (int)JobStatus.Completed),
            Patience,
            ct);

        // Assert
        completed.Should().BeTrue();
        (await SlackJobsAsync(host, ct)).Should().ContainSingle().Which.Should().Be(new SlackJob((int)JobStatus.Completed, 2));
        slack.Answers.Should().Equal(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Queued_post_with_a_revoked_token_fails_its_job_on_the_first_attempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack(StubSlack.Answer(HttpStatusCode.OK, """{"ok":false,"error":"token_revoked"}"""));
        await using var host = await StartAsync(new SlackHost(DeliverToJobQueue: true, slack), ct);
        var formId = await SeedFormAsync(host, new TenantSeed(SlackOn), ct);
        using var respondent = host.CreateClient();

        // Act
        await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        var failed = await JobsTestWait.UntilAsync(
            async () => (await SlackJobsAsync(host, ct)).Any(job => job.Status == (int)JobStatus.Failed),
            Patience,
            ct);

        // Assert
        failed.Should().BeTrue();
        (await SlackJobsAsync(host, ct)).Should().ContainSingle().Which.AttemptCount.Should().Be(1);
        slack.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, SlackOff)]
    [InlineData(true, SlackOff)]
    public async Task Tenant_without_Slack_settings_gets_no_job_and_no_post(bool deliverToJobQueue, string? slackSettings)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack();
        await using var host = await StartAsync(new SlackHost(deliverToJobQueue, slack), ct);
        var formId = await SeedFormAsync(host, new TenantSeed(slackSettings), ct);
        using var respondent = host.CreateClient();

        // Act
        await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        var sent = await WaitForCompletedEventSentAsync(host, ct);

        // Assert
        sent.Should().BeTrue();
        (await SlackJobsAsync(host, ct)).Should().BeEmpty();
        slack.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Inline_Slack_posts_once_while_a_webhook_endpoint_of_the_tenant_keeps_failing(HttpStatusCode webhookAnswer)
    {
        // Arrange — the webhook handler is registered before Slack's, and its failure makes the relay retry the row.
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack();
        await using var receiver = new StubWebHookReceiver();
        await using var host = await StartAsync(new SlackHost(DeliverToJobQueue: false, slack), ct);
        var formId = await SeedFormAsync(host, new TenantSeed(SlackOn, WebHookTo(receiver.UrlFor("down", webhookAnswer))), ct);
        using var respondent = host.CreateClient();

        // Act
        await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        var retried = await JobsTestWait.UntilAsync(async () => (await CompletedEventAsync(host, ct)).Attempts >= 2, Patience, ct);

        // Assert
        retried.Should().BeTrue();
        receiver.Received.Should().NotBeEmpty();
        slack.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Inline_Slack_is_not_posted_again_when_the_relay_retries_after_a_later_handler_failed()
    {
        // Arrange — registered last, after Slack, like Reporting, and failing once as on a database hiccup.
        var ct = TestContext.Current.CancellationToken;
        var slack = new StubSlack();
        var reporting = new FailsOnceHandler();
        await using var host = await StartAsync(
            new SlackHost(DeliverToJobQueue: false, slack, services => services.AddSingleton<IOutboxIntegrationEventHandler>(reporting)),
            ct);
        var formId = await SeedFormAsync(host, new TenantSeed(SlackOn), ct);
        using var respondent = host.CreateClient();

        // Act
        await SubmitAsync(respondent, new Submit(formId, IsComplete: true), ct);
        var sent = await JobsTestWait.UntilAsync(
            async () => await CompletedEventAsync(host, ct) is { Status: 1, Attempts: 1 }, Patience, ct);

        // Assert
        sent.Should().BeTrue();
        reporting.Calls.Should().Be(2);
        slack.Calls.Should().Be(1);
    }

    private Task<FanOutHost> StartAsync(SlackHost setup, CancellationToken ct) =>
        FanOutHost.StartAsync(
            fixture,
            new FanOutHostSetup(
                setup.DeliverToJobQueue,
                services =>
                {
                    services.AddHttpClient(SlackClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => setup.Slack);
                    setup.ConfigureServices?.Invoke(services);
                })
            {
                Settings = new Dictionary<string, string?>
                {
                    [StubWebHookReceiver.AllowPrivateNetworkTargetsSetting] = "true",
                    ["Endatix:WebHooks:ServerSettings:RetryAttempts"] = "1",
                    ["Endatix:WebHooks:ServerSettings:Delay"] = "1",
                    ["Endatix:Outbox:BackoffBaseSeconds"] = "1",
                    ["Endatix:Outbox:BackoffCapSeconds"] = "1",
                    [$"Endatix:BackgroundJobs:JobTypes:{SlackNotificationOutboxHandler.JobType}:BackoffBaseSeconds"] = "1",
                    [$"Endatix:BackgroundJobs:JobTypes:{SlackNotificationOutboxHandler.JobType}:BackoffCapSeconds"] = "1",
                },
            },
            ct);

    // A public, enabled form with a published definition, in a tenant with the seed's settings, or with no settings row
    // at all when it has no Slack settings.
    private static async Task<long> SeedFormAsync(FanOutHost host, TenantSeed seed, CancellationToken ct)
    {
        var tenantId = await new IntegrationSeedBuilder(host.Services).SeedTenantAsync($"slack-{Guid.NewGuid():N}", cancellationToken: ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Set<TenantSettings>().IgnoreQueryFilters().Where(row => row.TenantId == tenantId).ExecuteDeleteAsync(ct);
        if (seed.Slack is not null)
        {
            db.Set<TenantSettings>().Add(
                new TenantSettings(tenantId, slackSettingsJson: seed.Slack, webHookSettingsJson: seed.WebHooks));
        }

        var form = Form.Create(new FormCreateArgs(TenantId: tenantId, Name: "Slack form", IsEnabled: true, IsPublic: true));
        db.Forms.Add(form);
        await db.SaveChangesAsync(ct);
        form.AddFormDefinition(new FormDefinition(
            tenantId, isDraft: false, jsonData: """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q"}]}]}"""));
        await db.SaveChangesAsync(ct);
        return form.Id;
    }

    private static async Task<HttpStatusCode> SubmitAsync(HttpClient respondent, Submit submit, CancellationToken ct)
    {
        using var response = await respondent.PostAsJsonAsync(
            $"/api/forms/{submit.FormId}/submissions",
            new { isComplete = submit.IsComplete, jsonData = """{"q":"a"}""", currentPage = 0 },
            ct);
        return response.StatusCode;
    }

    private static Task<bool> WaitForCompletedEventSentAsync(FanOutHost host, CancellationToken ct) =>
        JobsTestWait.UntilAsync(
            async () => await host.Database.CountAsync(
                $"""SELECT count(*) FROM "OutboxMessages" WHERE "EventType" = '{SubmissionLifecycleEvent.EventTypes.Completed}' AND "Status" = 1""",
                ct) == 1,
            Patience,
            ct);

    private static string WebHookTo(string url) =>
        JsonSerializer.Serialize(new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                ["SubmissionCompleted"] = new()
                {
                    IsEnabled = true,
                    WebHookEndpoints = [new WebHookEndpointConfig { Url = url }],
                },
            },
        });

    private static async Task<(int Status, int Attempts)> CompletedEventAsync(FanOutHost host, CancellationToken ct) =>
        (await host.Database.QueryAsync(
            $"""SELECT "Status", "Attempts" FROM "OutboxMessages" WHERE "EventType" = '{SubmissionLifecycleEvent.EventTypes.Completed}'""",
            reader => (reader.GetInt32(0), reader.GetInt32(1)),
            ct)).SingleOrDefault((-1, -1));

    private static Task<List<SlackJob>> SlackJobsAsync(FanOutHost host, CancellationToken ct) =>
        host.Database.QueryAsync(
            $"""SELECT "Status", "AttemptCount" FROM jobs."BackgroundJobs" WHERE "JobType" = '{SlackNotificationOutboxHandler.JobType}'""",
            reader => new SlackJob(reader.GetInt32(0), reader.GetInt32(1)),
            ct);

    private sealed record SlackJob(int Status, int AttemptCount);

    private sealed record Submit(long FormId, bool IsComplete);

    private sealed record SlackHost(
        bool DeliverToJobQueue, StubSlack Slack, Action<IServiceCollection>? ConfigureServices = null);

    private sealed record TenantSeed(string? Slack, string? WebHooks = null);

    /// <summary>Stands in for a handler registered after Slack's, such as Reporting's, that fails its first try.</summary>
    private sealed class FailsOnceHandler : IOutboxIntegrationEventHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public IReadOnlyCollection<string> EventTypes { get; } = [SubmissionLifecycleEvent.EventTypes.Completed];

        public Task HandleAsync(IOutboxMessage message, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _calls) == 1
                ? Task.FromException(new InvalidOperationException("the store did not answer"))
                : Task.CompletedTask;
    }

    /// <summary>
    /// Stands in for Slack's API: answers each post with the next scripted answer, then with ok, and records them.
    /// </summary>
    private sealed class StubSlack(params Func<CancellationToken, Task<HttpResponseMessage>>[] script) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Func<CancellationToken, Task<HttpResponseMessage>>> _script = new(script);
        private readonly ConcurrentQueue<(string? Authorization, string Body)> _posts = new();
        private readonly ConcurrentQueue<HttpStatusCode> _answers = new();

        public static Func<CancellationToken, Task<HttpResponseMessage>> Hang { get; } = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException(ct);
        };

        public int Calls => _posts.Count;

        public IReadOnlyCollection<(string? Authorization, string Body)> Posts => _posts;

        public IReadOnlyCollection<HttpStatusCode> Answers => _answers;

        public static Func<CancellationToken, Task<HttpResponseMessage>> Answer(HttpStatusCode status, string body = "") =>
            _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _posts.Enqueue((request.Headers.Authorization?.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            var answer = _script.TryDequeue(out var scripted)
                ? await scripted(cancellationToken)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""") };
            _answers.Enqueue(answer.StatusCode);
            return answer;
        }

        // The factory rotates handlers; this one is shared by the test and must keep recording.
        protected override void Dispose(bool disposing)
        {
        }
    }
}
