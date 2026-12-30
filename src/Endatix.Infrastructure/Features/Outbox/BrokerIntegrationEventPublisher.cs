using System.Diagnostics;
using Endatix.Messaging;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Delivers an outbox message through a message broker: the row's small body as one CloudEvent, published once to the
/// queue of each subscriber. The relay marks the row sent only when every queue confirmed it.
/// </summary>
/// <remarks>
/// <para>
/// Every queue is tried on each attempt, also after one refused, so a refusing queue never keeps the event from the
/// others. A retry can send a queue the event again; the subscriber's job key, message id and subscriber, absorbs it.
/// </para>
/// <para>
/// The relay claims a batch under one lease and calls this once per row, in one scope per batch. Publishing the whole
/// batch gets half the lease, and each row what is left of it, so a broker that stops confirming cannot keep the batch
/// past its lease, where another relay instance would claim the same rows. Once the broker cannot take a publish, the
/// rest of the batch fails at once instead of waiting.
/// </para>
/// </remarks>
internal sealed partial class BrokerIntegrationEventPublisher(
    IMessagePublisher publisher,
    OutboxSubscriberQueues queues,
    IOptions<OutboxOptions> options,
    TimeProvider clock,
    ILogger<BrokerIntegrationEventPublisher> logger) : IIntegrationEventPublisher
{
    private static readonly ActivitySource _activitySource = new(OutboxTelemetry.SourceName);

    private readonly TimeSpan _budget = options.Value.Lease / 2;
    private DateTimeOffset? _batchDeadline;

    /// <inheritdoc />
    public async Task PublishAsync(IOutboxMessage message, CancellationToken cancellationToken)
    {
        message = LegacyOutboxEvents.Translate(message);
        var deadline = _batchDeadline ??= clock.GetUtcNow() + _budget;
        var targets = queues.For(message.EventType);
        if (targets.Count == 0)
        {
            LogNoSubscriber(message.Id, message.EventType);
            return;
        }

        using var activity = StartPublish(message);
        var cloudEvent = OutboxCloudEvents.From(message, activity);
        var timeLeft = deadline - clock.GetUtcNow();
        ThrowIfCannotPublish(message, timeLeft);

        using var limit = new RowLimit(timeLeft, clock, cancellationToken);
        var refusals = await Task.WhenAll(targets.Select(queue => PublishToAsync(queue, cloudEvent, limit)));
        ThrowIfRefused(message, targets.Count, [.. refusals.OfType<string>()]);
    }

    private void ThrowIfCannotPublish(IOutboxMessage message, TimeSpan timeLeft)
    {
        if (timeLeft <= TimeSpan.Zero)
        {
            throw new MessageNotConfirmedException(
                $"Outbox message {message.Id} ({message.EventType}) was not published: its batch used up the {_budget} " +
                "it may spend publishing, half the relay's lease. It is retried.");
        }

        if (!publisher.CanPublish)
        {
            throw new MessageNotConfirmedException(
                $"Outbox message {message.Id} ({message.EventType}) was not published: the broker cannot take a publish " +
                "now. It is retried.");
        }
    }

    // Returns why the queue did not confirm, or null when it did. Only the relay's own cancellation stops the row.
    private async Task<string?> PublishToAsync(string queue, CloudEvent cloudEvent, RowLimit limit)
    {
        try
        {
            await publisher.PublishAsync(queue, cloudEvent, limit.Token);
            return null;
        }
        catch (Exception exception) when (!limit.RelayStopping)
        {
            return exception is OperationCanceledException
                ? $"the queue '{queue}' did not confirm in time"
                : exception.Message;
        }
    }

    private static void ThrowIfRefused(IOutboxMessage message, int queueCount, string[] refusals)
    {
        if (refusals.Length > 0)
        {
            throw new MessageNotConfirmedException(
                $"Outbox message {message.Id} ({message.EventType}) was not confirmed by {refusals.Length} of its " +
                $"{queueCount} queues; it is retried until every queue confirmed. {string.Join(" ", refusals)}");
        }
    }

    private static Activity? StartPublish(IOutboxMessage message) =>
        _activitySource.StartActivity(
            "outbox.publish",
            ActivityKind.Producer,
            OutboxTelemetry.ParentOf(message),
            tags: [new("endatix.outbox.message_id", message.Id), new(OutboxTelemetry.EventTypeTag, message.EventType)]);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Outbox message {MessageId} has no subscriber for event type '{EventType}'.")]
    private partial void LogNoSubscriber(long messageId, string eventType);

    /// <summary>The time a row has left, cut short when the relay stops.</summary>
    private sealed class RowLimit : IDisposable
    {
        private readonly CancellationToken _relay;
        private readonly CancellationTokenSource _timeLeft;
        private readonly CancellationTokenSource _either;

        public RowLimit(TimeSpan timeLeft, TimeProvider clock, CancellationToken relay)
        {
            _relay = relay;
            _timeLeft = new CancellationTokenSource(timeLeft, clock);
            _either = CancellationTokenSource.CreateLinkedTokenSource(relay, _timeLeft.Token);
        }

        public CancellationToken Token => _either.Token;

        public bool RelayStopping => _relay.IsCancellationRequested;

        public void Dispose()
        {
            _either.Dispose();
            _timeLeft.Dispose();
        }
    }
}
