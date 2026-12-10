using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

/// <summary>
/// Best-effort handlers inline: whether they run never depends on another handler of the message, and a retry of the
/// message never runs them again.
/// </summary>
public sealed class CompositeIntegrationEventPublisherBestEffortTests
{
    private const string Completed = "submission.completed";

    private readonly List<string> _ran = [];

    [Fact]
    public async Task PublishAsync_HandlerBeforeItFails_StillRunsTheBestEffortHandler()
    {
        // Arrange — registered first, as webhooks are, and failing.
        var publisher = Publisher(new Handler("webhook", _ran, new InvalidOperationException("endpoint 500")), new BestEffort(_ran));

        // Act
        var publish = () => publisher.PublishAsync(Message(attempts: 0), TestContext.Current.CancellationToken);

        // Assert
        await publish.Should().ThrowAsync<InvalidOperationException>();
        _ran.Should().Equal("best-effort", "webhook");
    }

    [Fact]
    public async Task PublishAsync_RetriedMessage_DoesNotRunTheBestEffortHandlerAgain()
    {
        // Arrange
        var publisher = Publisher(new Handler("reporting", _ran), new BestEffort(_ran));

        // Act
        await publisher.PublishAsync(Message(attempts: 1), TestContext.Current.CancellationToken);

        // Assert
        _ran.Should().Equal("reporting");
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(OutboxPermanentFailureException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task PublishAsync_BestEffortHandlerThrows_RunsTheOthersAndDoesNotFailTheMessage(Type failure)
    {
        // Arrange — a permanent failure would otherwise fail the row for every handler, and a timeout is a cancellation
        // that is not the relay's.
        var exception = (Exception)Activator.CreateInstance(failure, "slack failed")!;
        var publisher = Publisher(new BestEffort(_ran, exception), new Handler("reporting", _ran));

        // Act
        var publish = () => publisher.PublishAsync(Message(attempts: 0), TestContext.Current.CancellationToken);

        // Assert
        await publish.Should().NotThrowAsync();
        _ran.Should().Equal("best-effort", "reporting");
    }

    [Fact]
    public async Task PublishAsync_RelayCancelsDuringTheBestEffortHandler_Rethrows()
    {
        // Arrange — the relay stops while the post is under way.
        using var relay = new CancellationTokenSource();
        var publisher = Publisher(new CancelsTheRelay(_ran, relay));

        // Act
        var publish = () => publisher.PublishAsync(Message(attempts: 0), relay.Token);

        // Assert
        await publish.Should().ThrowAsync<OperationCanceledException>();
    }

    private static CompositeIntegrationEventPublisher Publisher(params IOutboxIntegrationEventHandler[] handlers) =>
        new(handlers, NullLogger<CompositeIntegrationEventPublisher>.Instance);

    private static Row Message(int attempts) => new(1, Completed, "{}", 1, attempts);

    private class Handler(string name, List<string> ran, Exception? failure = null) : IOutboxIntegrationEventHandler
    {
        public IReadOnlyCollection<string> EventTypes { get; } = [Completed];

        public Task HandleAsync(IOutboxMessage message, CancellationToken cancellationToken)
        {
            ran.Add(name);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private sealed class BestEffort(List<string> ran, Exception? failure = null)
        : Handler("best-effort", ran, failure), IBestEffortOutboxHandler;

    private sealed class CancelsTheRelay(List<string> ran, CancellationTokenSource relay) : IBestEffortOutboxHandler
    {
        public IReadOnlyCollection<string> EventTypes { get; } = [Completed];

        public async Task HandleAsync(IOutboxMessage message, CancellationToken cancellationToken)
        {
            ran.Add("best-effort");
            await relay.CancelAsync();
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed record Row(long Id, string EventType, string Payload, long TenantId, int Attempts) : IOutboxMessage
    {
        public DateTimeOffset OccurredAt => DateTimeOffset.UnixEpoch;

        public int SchemaVersion => 1;

        public string? TraceId => null;
    }
}
