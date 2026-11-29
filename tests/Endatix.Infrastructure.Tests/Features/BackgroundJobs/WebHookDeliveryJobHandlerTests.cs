using System.Net;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.BackgroundJobs;

public sealed class WebHookDeliveryJobHandlerTests : IDisposable
{
    private const long TenantId = 5;
    private const string EndpointUrl = "https://hooks.example.test/receive?token=secret";

    private readonly List<OutboxMessage> _messages = [];
    private readonly IRepository<OutboxMessage> _outbox = Substitute.For<IRepository<OutboxMessage>>();
    private readonly RecordingHttpHandler _http = new(HttpStatusCode.OK);
    private readonly IRepository<Form> _forms = Substitute.For<IRepository<Form>>();
    private readonly IRepository<TenantSettings> _tenantSettings = Substitute.For<IRepository<TenantSettings>>();
    private readonly string _bindingDatabase = Guid.NewGuid().ToString();
    private readonly List<DbContext> _contexts = [];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WebHookDeliveryJobHandlerTests()
    {
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>())
            .Returns(Form.Create(12, new FormCreateArgs(TenantId, "inheriting")));
        // Evaluates the handler's specification against the seeded rows, so the tenant scoping is exercised.
        _outbox
            .FirstOrDefaultAsync(Arg.Any<OutboxMessageByIdForTenantSpec>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<OutboxMessageByIdForTenantSpec>().Evaluate(_messages).FirstOrDefault());
        _tenantSettings
            .FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(new TenantSettings(TenantId, webHookSettingsJson: ConfigJson(EndpointUrl)));
    }

    public void Dispose()
    {
        _http.Dispose();
        foreach (var context in _contexts)
        {
            context.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteAsync_LegacyRetryWithNoDurableBinding_RefusesWithoutPosting()
    {
        var messageId = await SeedMessageAsync(TenantId);
        var job = Job(messageId, WebHookEndpointKey.Of(EndpointUrl)) with { AttemptCount = 2 };

        var result = await CreateHandler().ExecuteAsync(job, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SeparateWorkerRetryCannotFollowReplacementOrInheritedOwner(bool inherit)
    {
        var form = Form.Create(12, new FormCreateArgs(TenantId, "fixture", WebHookSettingsJson: ConfigJson(EndpointUrl)));
        form.UpdateWebHookSigning(WebHookEndpointKey.Of(EndpointUrl), "synthetic-protected", DateTimeOffset.UnixEpoch);
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>()).Returns(form);
        var messageId = await SeedMessageAsync(TenantId);
        var job = Job(messageId, WebHookEndpointKey.Of(EndpointUrl));
        var ct = TestContext.Current.CancellationToken;
        _http.Status = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<WebHookDeliveryFailedException>(() => CreateHandler().ExecuteAsync(job, ct));
        form.UpdateWebHookSettings(null);
        if (!inherit)
        {
            form.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(ConfigJson(EndpointUrl)));
        }

        var retry = await CreateHandler().ExecuteAsync(job with { AttemptCount = 2 }, ct);
        retry.Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_LegacyRetryOnAnotherWorkerDeliversToTheSameBinding()
    {
        var job = Job(await SeedMessageAsync(TenantId), WebHookEndpointKey.Of(EndpointUrl));
        _http.Status = HttpStatusCode.BadGateway;
        await Assert.ThrowsAsync<WebHookDeliveryFailedException>(() => CreateHandler().ExecuteAsync(job, Ct));
        _http.Status = HttpStatusCode.Accepted;

        var retry = await CreateHandler().ExecuteAsync(job with { AttemptCount = 2 }, Ct);

        retry.IsSuccess.Should().BeTrue();
        _http.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LegacyFirstAttemptCannotAdoptChangedOwnerOrRecreatedDestination(bool inherit)
    {
        var form = Form.Create(12, new FormCreateArgs(TenantId, "fixture", WebHookSettingsJson: ConfigJson(EndpointUrl)));
        form.UpdateWebHookSettings(null);
        if (!inherit)
        {
            form.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(ConfigJson(EndpointUrl)));
        }
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>()).Returns(form);
        var job = Job(await SeedMessageAsync(TenantId), WebHookEndpointKey.Of(EndpointUrl));

        (await CreateHandler().ExecuteAsync(job, Ct)).Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_PinnedJobRetriesWithoutLegacyAdoption()
    {
        var messageId = await SeedMessageAsync(TenantId);
        var key = WebHookEndpointKey.Of(EndpointUrl);
        var job = Job(messageId, key) with
        {
            AttemptCount = 2,
            PayloadJson = BackgroundJobPayloadSerializer.Serialize(new WebHookDeliveryPayload(messageId, key) { Generation = Guid.Empty })
        };

        (await CreateHandler().ExecuteAsync(job, Ct)).IsSuccess.Should().BeTrue();
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_ConcurrentFirstWorkersOnlyPostToTheWinningOwner()
    {
        var job = Job(await SeedMessageAsync(TenantId), WebHookEndpointKey.Of(EndpointUrl));
        var insertStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = CreateHandler(beforeInsert: async () =>
        {
            insertStarted.SetResult();
            await resume.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        });
        var tenantAttempt = delayed.ExecuteAsync(job, Ct);
        await insertStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        _http.Requests.Should().BeEmpty();
        var form = Form.Create(12, new FormCreateArgs(TenantId, "form-owned", WebHookSettingsJson: ConfigJson(EndpointUrl)));
        _forms.FirstOrDefaultAsync(Arg.Any<FormSpecifications.ByIdForTenant>(), Arg.Any<CancellationToken>()).Returns(form);
        try
        {
            (await CreateHandler().ExecuteAsync(job, Ct)).IsSuccess.Should().BeTrue();
        }
        finally
        {
            resume.SetResult();
        }

        (await tenantAttempt).Status.Should().Be(ResultStatus.Invalid);
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_Delivers_WithHookIdEqualToOutboxMessageId()
    {
        // Arrange
        var messageId = await SeedMessageAsync(TenantId);
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        var request = _http.Requests.Should().ContainSingle().Subject;
        request.Headers.GetValues(WebHookRequestHeaders.HookId).Should().Equal(messageId.ToString());
        request.RequestUri.Should().Be(new Uri(EndpointUrl));
    }

    [Fact]
    public async Task ExecuteAsync_EndpointRemoved_ReturnsFailure()
    {
        // Arrange — the job was enqueued for an endpoint that has since been removed from the configuration.
        var messageId = await SeedMessageAsync(TenantId);
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(
            Job(messageId, WebHookEndpointKey.Of("https://removed.example.test/")), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("The webhook endpoint is no longer configured.");
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_OutboxMessageOfOtherTenant_ReturnsFailure()
    {
        // Arrange — the job belongs to tenant 5, the message to tenant 6.
        var messageId = await SeedMessageAsync(tenantId: 6);
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("The outbox message no longer exists.");
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_EndpointAnswersServerError_ThrowsWithoutUrl()
    {
        // Arrange
        var messageId = await SeedMessageAsync(TenantId);
        _http.Status = HttpStatusCode.ServiceUnavailable;
        var handler = CreateHandler();

        // Act
        var act = () => handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert — a retryable failure, and the URL's token never reaches the message.
        (await act.Should().ThrowAsync<WebHookDeliveryFailedException>())
            .Which.Message.Should().NotContain("secret");
    }

    [Fact]
    public async Task ExecuteAsync_EndpointAddressRefused_ReturnsAFinalFailure()
    {
        // Arrange
        var messageId = await SeedMessageAsync(TenantId);
        _http.Refuses = true;
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert — Invalid is not retried by the job runtime, and the reason names no address.
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(WebHookDeliveryJobHandler.EndpointAddressNotAllowed);
    }

    [Fact]
    public async Task ExecuteAsync_EndpointAddressRefused_LogsTheKeyAndFormIdNotTheUrl()
    {
        // Arrange
        var messageId = await SeedMessageAsync(TenantId);
        _http.Refuses = true;
        var logger = new TextLogger();
        var handler = CreateHandler(logger);

        // Act
        await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        var refusal = logger.Messages.Should().ContainSingle(message => message.Contains("was refused")).Subject;
        refusal.Should().Contain(WebHookEndpointKey.Of(EndpointUrl)).And.Contain("form 12")
            .And.NotContain("hooks.example.test").And.NotContain("secret");
    }

    [Fact]
    public async Task ExecuteAsync_EventDisabled_ReturnsFailure()
    {
        // Arrange
        var messageId = await SeedMessageAsync(TenantId);
        _tenantSettings
            .FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(new TenantSettings(TenantId, webHookSettingsJson: ConfigJson(EndpointUrl, isEnabled: false)));
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("Webhook delivery for this event is disabled.");
        _http.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_SubmissionClosed_DeliversWithoutReadingThePayloadToDecide()
    {
        // Arrange
        var messageId = await SeedMessageAsync(
            TenantId,
            "submission.closed",
            """{"formId":"12","submissionId":"34","tenantId":"5","collectionStatus":{"code":"quota_full","phase":"closed"}}""");
        _tenantSettings
            .FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(new TenantSettings(TenantId, webHookSettingsJson: ConfigJson(EndpointUrl, eventName: "SubmissionClosed")));
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _http.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_JobQueuedForALegacyRow_DeliversItAsSubmissionClosed()
    {
        // Arrange — a job an earlier version queued for its screen-out row, delivered after the upgrade.
        var messageId = await SeedMessageAsync(
            TenantId,
            "submission.collection_status_changed",
            """{"formId":"12","submissionId":"34","tenantId":"5","collectionStatus":"screen_out","previousCollectionStatus":"in_progress"}""");
        _tenantSettings
            .FirstOrDefaultAsync(Arg.Any<TenantSettingsByTenantIdSpec>(), Arg.Any<CancellationToken>())
            .Returns(new TenantSettings(TenantId, webHookSettingsJson: ConfigJson(EndpointUrl, eventName: "SubmissionClosed")));
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        var request = _http.Requests.Should().ContainSingle().Subject;
        request.Headers.GetValues(WebHookRequestHeaders.Event).Should().Equal("submission_closed");
        var body = JsonDocument.Parse(_http.Bodies.Single()).RootElement;
        body.GetProperty("payload").GetProperty("collectionStatus").GetProperty("phase").GetString().Should().Be("closed");
    }

    [Theory]
    [InlineData("submission.started", WebHookDeliveryJobHandler.NotAWebHookEvent)]
    public async Task ExecuteAsync_EventThatIsNoWebHook_RefusesWithItsOwnReason(string eventType, string expectedReason)
    {
        // Arrange
        var messageId = await SeedMessageAsync(TenantId, eventType);
        var handler = CreateHandler();

        // Act
        var result = await handler.ExecuteAsync(Job(messageId, WebHookEndpointKey.Of(EndpointUrl)), CancellationToken.None);

        // Assert
        result.ValidationErrors.Should().ContainSingle().Which.ErrorMessage.Should().Be(expectedReason);
        _http.Requests.Should().BeEmpty();
    }

    private WebHookDeliveryJobHandler CreateHandler(ILogger<WebHookDeliveryJobHandler>? logger = null, Func<Task>? beforeInsert = null)
    {
        var db = new LegacyWebHookBindingTestDb(_bindingDatabase, beforeInsert);
        _contexts.Add(db);
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(WebHookDeliveryJobHandler.HttpClientName).Returns(_ => new HttpClient(_http, disposeHandler: false));
        return new WebHookDeliveryJobHandler(
            _outbox,
            new WebHookJobDestinationReader(new WebHookEventConfigReader(_forms, _tenantSettings, NullLogger<WebHookEventConfigReader>.Instance),
                new LegacyWebHookJobBindings(db)),
            clients,
            NullLoggerFactory.Instance,
            logger ?? NullLogger<WebHookDeliveryJobHandler>.Instance);
    }

    private Task<long> SeedMessageAsync(
        long tenantId,
        string eventType = "submission.completed",
        string payload = """{"formId":"12","submissionId":"34","tenantId":"5"}""")
    {
        var message = new OutboxMessage(
            eventType,
            payload,
            tenantId,
            DateTime.UtcNow,
            1);
        var id = 9_000L + _messages.Count;
        message.Id = id;
        _messages.Add(message);
        return Task.FromResult(id);
    }

    private static BackgroundJobContext Job(long messageId, string endpointKey) =>
        new(1, WebHookDeliveryPayload.JobType, TenantId,
            JsonSerializer.Serialize(new { outboxMessageId = messageId, endpointKey }), 1);

    private static string ConfigJson(string url, bool isEnabled = true, string eventName = "SubmissionCompleted") =>
        JsonSerializer.Serialize(new WebHookConfiguration
        {
            Events = new Dictionary<string, WebHookEventConfig>
            {
                [eventName] = new()
                {
                    IsEnabled = isEnabled,
                    WebHookEndpoints = [new WebHookEndpointConfig { Url = url }],
                },
            },
        });

    private sealed class TextLogger : ILogger<WebHookDeliveryJobHandler>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private sealed class RecordingHttpHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = status;

        // Fails the request the way the connect-time check does.
        public bool Refuses { get; set; }

        public List<HttpRequestMessage> Requests { get; } = [];

        // The request content is disposed once the send returns, so its body is read here.
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Refuses)
            {
                throw new HttpRequestException(
                    "Connection refused", new OutboundAddressRefusedException(OutboundAddressRefusalReason.NonPublicAddress));
            }

            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(Status);
        }
    }
}

public sealed class WebHookJobRegistrationTests
{
    [Fact]
    public void AddWebHookProcessing_Default_KeepsLegacyClientRetryAttempts()
    {
        // Arrange
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        // Act
        services.AddWebHookProcessing();
        using var provider = services.BuildServiceProvider();

        // Assert — the client the relay and the legacy queue deliver through keeps its own retries; only webhook
        // jobs use the client without them.
        var settings = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<WebHookSettings>>().Value;
        settings.ServerSettings.RetryAttempts.Should().Be(5);
        provider.GetRequiredService<WebHookServer>().Should().NotBeNull();
        provider.GetRequiredService<IHttpClientFactory>().CreateClient(WebHookDeliveryJobHandler.HttpClientName)
            .Should().NotBeNull();
    }

    [Fact]
    public void AddWebHookProcessing_Default_DeclaresTheTunedWebHookDeliverySettings()
    {
        // Arrange
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

        // Act
        services.AddWebHookProcessing();
        using var provider = services.BuildServiceProvider();

        // Assert — every host gets these, whatever its configuration holds.
        provider.GetServices<BackgroundJobTypeDefaults>().Should().ContainSingle().Which.Should().Be(
            new BackgroundJobTypeDefaults
            {
                MaxAttempts = 8,
                MaxRuntimeMinutes = 5,
                BackoffBaseSeconds = 10,
                BackoffCapSeconds = 3600,
                RetentionDays = 3,
                MaxConcurrency = 4,
            } with
            { JobType = WebHookDeliveryPayload.JobType });
    }
}
