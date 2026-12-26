using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Receives from quorum queues. Disposing it stops every consumer that still runs.</summary>
internal sealed class RabbitMqMessageConsumer(BrokerConnection connection, QueueSafetyCheck safety, ILogger<RabbitMqMessageConsumer> logger)
    : IMessageConsumer, IAsyncDisposable
{
    // The longest wait a .NET timer supports is a little more. A longer deadline would fail every message.
    private static readonly TimeSpan _longestDeadline = TimeSpan.FromMilliseconds(int.MaxValue);

    private readonly ConcurrentDictionary<RunningConsumer, bool> _running = new();

    public async Task<IAsyncDisposable> ConsumeAsync(Subscription subscription, Func<Delivery, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(subscription.HandlerDeadline, _longestDeadline);
        await safety.VerifyAsync(subscription.Queue, deliveryLimit: null, cancellationToken);
        var consumer = new RunningConsumer(subscription.FreeSlots, stopped => _running.TryRemove(stopped, out _));
        _running.TryAdd(consumer, true);
        try
        {
            var subscriber = new QueueSubscriber(token => connection.OpenChannelAsync(null, token), subscription, logger);
            await consumer.StartAsync(subscriber, new(subscription, handler, logger), cancellationToken);
            return consumer;
        }
        catch
        {
            await consumer.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync() => await Task.WhenAll(_running.Keys.Select(consumer => consumer.DisposeAsync().AsTask()));
}
