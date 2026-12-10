using System.Net;
using System.Text.Json;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Integrations.Slack;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Integrations.Slack;

public sealed class SlackNotificationOutboxHandlerTests
{
    private const long TenantId = SlackTargetsTests.TenantId;
    private const long SubmissionId = 42;
    private const long FormId = 7;

    private readonly IRepository<TenantSettings> _settings = Substitute.For<IRepository<TenantSettings>>();
    private readonly IRepository<Submission> _submissions = Substitute.For<IRepository<Submission>>();
    private readonly ILogger<SlackNotificationOutboxHandler> _logger = Substitute.For<ILogger<SlackNotificationOutboxHandler>>();
    private SlackStub _slack = new(HttpStatusCode.OK, """{"ok":true}""");

    public SlackNotificationOutboxHandlerTests()
    {
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        GivenSettings(SlackTargetsTests.ActiveSettingsJson);
        GivenSubmission(new SlackSubmission(SubmissionId, FormId, "Q&A <draft>"));
    }

    [Fact]
    public void Read_MessageWithoutSubmissionId_ThrowsAsUnreadable()
    {
        // Arrange
        var message = Message("""{"tenantId":"1"}""");

        // Act
        var read = () => Handler().Read(message);

        // Assert
        read.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task RunAsync_ActiveAndComplete_PostsTheSubmissionLinkWithTheEscapedFormName()
    {
        // Act
        await RunAsync();

        // Assert
        _slack.Calls.Should().Be(1);
        using var body = JsonDocument.Parse(_slack.Content!);
        body.RootElement.GetProperty("text").GetString().Should().Be(
            ":page_with_curl: <https://hub/forms/7/submissions/42|New submission> for Q&amp;A &lt;draft&gt;");
    }

    [Fact]
    public async Task RunAsync_FormWithoutName_NamesTheFormById()
    {
        // Arrange
        GivenSubmission(new SlackSubmission(SubmissionId, FormId, " "));

        // Act
        await RunAsync();

        // Assert
        using var body = JsonDocument.Parse(_slack.Content!);
        body.RootElement.GetProperty("text").GetString().Should().EndWith("|New submission> for 7");
    }

    [Fact]
    public async Task RunAsync_SlackOff_PostsNothingAndReadsNoSubmission()
    {
        // Arrange
        GivenSettings("""{"Active":false}""");

        // Act
        await RunAsync();

        // Assert
        _slack.Calls.Should().Be(0);
        await _submissions.DidNotReceive().FirstOrDefaultAsync(
            Arg.Any<ISpecification<Submission, SlackSubmission>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_SubmissionGone_PostsNothing()
    {
        // Arrange
        GivenSubmission(null);

        // Act
        await RunAsync();

        // Assert
        _slack.Calls.Should().Be(0);
    }

    [Fact]
    public async Task RunAsync_SlackMayAnswerLater_ThrowsSoTheJobRetries()
    {
        // Arrange
        _slack = new SlackStub(HttpStatusCode.ServiceUnavailable, string.Empty);

        // Act
        var run = RunAsync;

        // Assert
        await run.Should().ThrowAsync<HttpRequestException>().WithMessage("*HTTP 503*");
    }

    [Fact]
    public async Task RunAsync_SlackRefusesTheConfiguration_FailsPermanently()
    {
        // Arrange
        _slack = new SlackStub(HttpStatusCode.OK, """{"ok":false,"error":"token_revoked"}""");

        // Act
        var run = RunAsync;

        // Assert
        await run.Should().ThrowAsync<OutboxPermanentFailureException>().WithMessage("*token_revoked*");
    }

    [Fact]
    public async Task HandleAsync_SlackAnswersAFailure_ThrowsForTheRelayToLogAndKeepsPostingThisTick()
    {
        // Arrange
        _slack = new SlackStub(HttpStatusCode.ServiceUnavailable, string.Empty);
        IOutboxIntegrationEventHandler inline = Handler();
        await ((Func<Task>)(() => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken)))
            .Should().ThrowAsync<HttpRequestException>();

        // Act
        var next = () => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        await next.Should().ThrowAsync<HttpRequestException>();
        _slack.Calls.Should().Be(2);
    }

    [Fact]
    public async Task HandleAsync_SlackRefusesTheConfiguration_ThrowsPermanentFailureForTheRelayToLog()
    {
        // Arrange
        _slack = new SlackStub(HttpStatusCode.OK, """{"ok":false,"error":"token_revoked"}""");
        IOutboxIntegrationEventHandler inline = Handler();

        // Act
        var handle = () => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        await handle.Should().ThrowAsync<OutboxPermanentFailureException>();
    }

    [Fact]
    public async Task HandleAsync_SlackNeverAnswers_GivesUpAfterTheInlineTimeoutNamingChannelAndReason()
    {
        // Arrange — the client here has no timeout of its own, so only the inline limit ends the post.
        IOutboxIntegrationEventHandler inline = Handler(new HangingSlack());
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        // Act
        var handle = () => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        await handle.Should().ThrowAsync<HttpRequestException>()
            .WithMessage("*channel c*no answer within 3 seconds*");
        elapsed.Elapsed.Should().BeLessThan(SlackNotificationOutboxHandler.InlineTimeout + TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task HandleAsync_RelayCancelsDuringThePost_Rethrows()
    {
        // Arrange
        using var relay = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        IOutboxIntegrationEventHandler inline = Handler(new HangingSlack());

        // Act
        var handle = () => inline.HandleAsync(CompletedMessage(), relay.Token);

        // Assert
        await handle.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task HandleAsync_SubmissionReadAsLongAsTheInlineTimeout_StillPostsAndKeepsPostingThisTick()
    {
        // Arrange — the first read takes the whole inline limit; Slack itself answers at once.
        _submissions.FirstOrDefaultAsync(Arg.Any<ISpecification<Submission, SlackSubmission>>(), Arg.Any<CancellationToken>())
            .Returns(
                call => SlowReadAsync(call.ArgAt<CancellationToken>(1)),
                _ => Task.FromResult<SlackSubmission?>(new SlackSubmission(SubmissionId, FormId, "Form")));
        IOutboxIntegrationEventHandler inline = Handler();
        await inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Act
        await inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        _slack.Calls.Should().Be(2);
    }

    [Fact]
    public async Task HandleAsync_AfterTheInlineTimeout_SkipsSlackForTheRestOfTheTick()
    {
        // Arrange
        var hanging = new HangingSlack();
        IOutboxIntegrationEventHandler inline = Handler(hanging);
        await ((Func<Task>)(() => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken)))
            .Should().ThrowAsync<HttpRequestException>();

        // Act
        await inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        hanging.Calls.Should().Be(1);
    }

    [Fact]
    public async Task HandleAsync_AfterSlackDidNotAnswer_SkipsSlackForTheRestOfTheTick()
    {
        // Arrange
        _slack = new SlackStub(new HttpRequestException("connection refused"));
        IOutboxIntegrationEventHandler inline = Handler();
        await ((Func<Task>)(() => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken)))
            .Should().ThrowAsync<HttpRequestException>();

        // Act
        await inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        _slack.Calls.Should().Be(1);
        LoggedLevels().Should().ContainSingle(level => level == LogLevel.Warning);
    }

    [Fact]
    public async Task HandleAsync_SlackOffAfterSlackDidNotAnswer_LogsNoSkippedNotification()
    {
        // Arrange
        _slack = new SlackStub(new HttpRequestException("connection refused"));
        IOutboxIntegrationEventHandler inline = Handler();
        await ((Func<Task>)(() => inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken)))
            .Should().ThrowAsync<HttpRequestException>();
        GivenSettings("""{"Active":false}""");

        // Act
        await inline.HandleAsync(CompletedMessage(), TestContext.Current.CancellationToken);

        // Assert
        LoggedLevels().Should().NotContain(LogLevel.Warning);
    }

    [Fact]
    public async Task HandleAsync_UnreadableMessage_ThrowsForTheRelayToLog()
    {
        // Arrange
        IOutboxIntegrationEventHandler inline = Handler();

        // Act
        var handle = () => inline.HandleAsync(Message("not json"), TestContext.Current.CancellationToken);

        // Assert
        await handle.Should().ThrowAsync<JsonException>();
        _slack.Calls.Should().Be(0);
    }

    [Fact]
    public async Task HandleAsync_RelayCancels_Rethrows()
    {
        // Arrange
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _settings.FirstOrDefaultAsync(Arg.Any<ISpecification<TenantSettings, string?>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(new OperationCanceledException(cancelled.Token)));
        IOutboxIntegrationEventHandler inline = Handler();

        // Act
        var handle = () => inline.HandleAsync(CompletedMessage(), cancelled.Token);

        // Assert
        await handle.Should().ThrowAsync<OperationCanceledException>();
    }

    private IEnumerable<LogLevel> LoggedLevels() =>
        _logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => (LogLevel)call.GetArguments()[0]!);

    private Task RunAsync() =>
        Handler().Read(CompletedMessage()).RunAsync(TestContext.Current.CancellationToken);

    private SlackNotificationOutboxHandler Handler() => Handler(_slack);

    private SlackNotificationOutboxHandler Handler(HttpMessageHandler slack)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(SlackClient.HttpClientName)
            .Returns(_ => new HttpClient(slack, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });
        return new SlackNotificationOutboxHandler(
            new SlackTargets(_settings, NullLogger<SlackTargets>.Instance),
            new SlackClient(factory),
            _submissions,
            _logger);
    }

    private static OutboxMessageStub CompletedMessage() =>
        Message($$"""{"tenantId":"{{TenantId}}","formId":"{{FormId}}","submissionId":"{{SubmissionId}}"}""");

    private static OutboxMessageStub Message(string payload) =>
        new(900, SubmissionLifecycleEvent.EventTypes.Completed, payload, TenantId);

    private void GivenSettings(string slackSettingsJson) =>
        _settings.FirstOrDefaultAsync(Arg.Any<ISpecification<TenantSettings, string?>>(), Arg.Any<CancellationToken>())
            .Returns(slackSettingsJson);

    private void GivenSubmission(SlackSubmission? submission) =>
        _submissions.FirstOrDefaultAsync(Arg.Any<ISpecification<Submission, SlackSubmission>>(), Arg.Any<CancellationToken>())
            .Returns(submission);

    private static async Task<SlackSubmission?> SlowReadAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(SlackNotificationOutboxHandler.InlineTimeout, cancellationToken);
        return new SlackSubmission(SubmissionId, FormId, "Form");
    }

    private sealed class HangingSlack : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }
    }
}
