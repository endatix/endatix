using System.Net;
using System.Text.Json;
using Endatix.Infrastructure.Integrations.Slack;

namespace Endatix.Infrastructure.Tests.Integrations.Slack;

public sealed class SlackClientTests
{
    private static readonly SlackTarget Target = new("https://hub", "t", "c");

    [Fact]
    public async Task PostAsync_SlackAccepts_PostsOnceWithTheTokenAndChannel()
    {
        // Arrange
        var stub = new SlackStub(HttpStatusCode.OK, """{"ok":true}""");

        // Act
        var result = await ClientOver(stub).PostAsync(Target, "hello", TestContext.Current.CancellationToken);

        // Assert
        result.Outcome.Should().Be(SlackPostOutcome.Posted);
        stub.Calls.Should().Be(1);
        stub.Url.Should().Be("https://slack.com/api/chat.postMessage");
        stub.Authorization.Should().Be("Bearer t");
        using var body = JsonDocument.Parse(stub.Content!);
        body.RootElement.GetProperty("channel").GetString().Should().Be("c");
        body.RootElement.GetProperty("text").GetString().Should().Be("hello");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.TooManyRequests, "")]
    [InlineData(HttpStatusCode.RequestTimeout, "")]
    [InlineData(HttpStatusCode.OK, """{"ok":false,"error":"ratelimited"}""")]
    [InlineData(HttpStatusCode.OK, """{"ok":false,"error":"internal_error"}""")]
    [InlineData(HttpStatusCode.OK, "<html>bad gateway</html>")]
    public async Task PostAsync_AnswerThatMayChange_IsTransient(HttpStatusCode status, string body)
    {
        // Arrange
        var stub = new SlackStub(status, body);

        // Act
        var result = await ClientOver(stub).PostAsync(Target, "hello", TestContext.Current.CancellationToken);

        // Assert
        result.Outcome.Should().Be(SlackPostOutcome.Transient);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"ok":false,"error":"token_revoked"}""", "token_revoked")]
    [InlineData(HttpStatusCode.OK, """{"ok":false,"error":"channel_not_found"}""", "channel_not_found")]
    [InlineData(HttpStatusCode.OK, """{"ok":false}""", "ok was not true")]
    [InlineData(HttpStatusCode.OK, "[]", "ok was not true")]
    [InlineData(HttpStatusCode.NotFound, "", "HTTP 404")]
    [InlineData(HttpStatusCode.Gone, "", "HTTP 410")]
    [InlineData(HttpStatusCode.Unauthorized, "", "HTTP 401")]
    public async Task PostAsync_ConfigurationRefused_IsRejected(HttpStatusCode status, string body, string reason)
    {
        // Arrange
        var stub = new SlackStub(status, body);

        // Act
        var result = await ClientOver(stub).PostAsync(Target, "hello", TestContext.Current.CancellationToken);

        // Assert
        result.Should().Be(SlackPostResult.Rejected(reason));
    }

    [Fact]
    public async Task PostAsync_ClientTimesOut_IsUnreachable()
    {
        // Arrange
        var stub = new SlackStub(new TaskCanceledException("timeout"));

        // Act
        var result = await ClientOver(stub).PostAsync(Target, "hello", TestContext.Current.CancellationToken);

        // Assert
        result.Outcome.Should().Be(SlackPostOutcome.Unreachable);
    }

    [Fact]
    public async Task PostAsync_NetworkFails_IsUnreachable()
    {
        // Arrange
        var stub = new SlackStub(new HttpRequestException("connection refused"));

        // Act
        var result = await ClientOver(stub).PostAsync(Target, "hello", TestContext.Current.CancellationToken);

        // Assert
        result.Should().Be(SlackPostResult.Unreachable("connection refused"));
    }

    [Fact]
    public async Task PostAsync_CallerCancels_Throws()
    {
        // Arrange
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stub = new SlackStub(new TaskCanceledException("cancelled"));

        // Act
        var post = () => ClientOver(stub).PostAsync(Target, "hello", cancelled.Token);

        // Assert
        await post.Should().ThrowAsync<OperationCanceledException>();
    }

    private static SlackClient ClientOver(SlackStub stub)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(SlackClient.HttpClientName).Returns(_ => new HttpClient(stub, disposeHandler: false));
        return new SlackClient(factory);
    }
}

/// <summary>Answers every Slack post the same way and records the last one.</summary>
internal sealed class SlackStub : HttpMessageHandler
{
    private readonly HttpStatusCode _status;
    private readonly string _body = string.Empty;
    private readonly Exception? _exception;

    public SlackStub(HttpStatusCode status, string body)
    {
        _status = status;
        _body = body;
    }

    public SlackStub(Exception exception) => _exception = exception;

    public int Calls { get; private set; }

    public string? Url { get; private set; }

    public string? Authorization { get; private set; }

    public string? Content { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Url = request.RequestUri?.ToString();
        Authorization = request.Headers.Authorization?.ToString();
        Content = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        if (_exception is not null)
        {
            throw _exception;
        }

        return new HttpResponseMessage(_status) { Content = new StringContent(_body) };
    }
}
