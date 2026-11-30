using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Threading.Channels;

namespace Endatix.Messaging.Tests;

internal sealed class InMemoryTransport : IMessageTransport, IDeadLetterAdmin
{
    private sealed class MessageQueue(Subscription subscription)
    {
        public Subscription Subscription { get; } = subscription;
        public Channel<Envelope> Ready { get; } = Channel.CreateUnbounded<Envelope>();
        public ConcurrentQueue<Envelope> Dead { get; } = new();

        public async Task DeliverAsync(Envelope message, Func<Envelope, CancellationToken, Task<Outcome>> handler,
            CancellationToken stopping)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var timeout = Subscription.HandlerDeadline;
            deadline.CancelAfter(timeout == default ? TimeSpan.FromSeconds(10) : timeout);
            Outcome outcome;
            try
            {
                outcome = await handler(message, deadline.Token).WaitAsync(deadline.Token);
            }
            catch (Exception)
            {
                outcome = Outcome.Retry;
            }
            Settle(message, outcome);
        }

        private void Settle(Envelope message, Outcome outcome)
        {
            if (outcome == Outcome.Ack)
            {
                return;
            }
            if (outcome == Outcome.Retry && message.DeliveryCount < Subscription.DeliveryLimit)
            {
                Ready.Writer.TryWrite(message with { DeliveryCount = message.DeliveryCount + 1 });
                return;
            }
            Dead.Enqueue(message);
        }
    }

    private readonly ConcurrentDictionary<string, MessageQueue> _queues = new();
    private readonly CancellationTokenSource _stopping = new();

    public Task DeclareAsync(IReadOnlyList<Subscription> topology, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var subscription in topology)
        {
            _queues.TryAdd(subscription.Queue, new MessageQueue(subscription));
        }
        return Task.CompletedTask;
    }

    public Task PublishAsync(Envelope message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queues = _queues.Values.Where(queue => queue.Subscription.Topics.Contains(message.Topic)).ToArray();
        if (queues.Length == 0)
        {
            throw new UnroutableMessageException(message.Topic);
        }
        var copy = message with { DeliveryCount = 0, Headers = message.Headers.ToFrozenDictionary() };
        foreach (var queue in queues)
        {
            queue.Ready.Writer.TryWrite(copy);
        }
        return Task.CompletedTask;
    }

    public Task<IAsyncDisposable> ConsumeAsync(ConsumerSettings settings, Func<Envelope, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(settings.Prefetch);
        cancellationToken.ThrowIfCancellationRequested();
        var target = _queues[settings.Queue];
        var stopping = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, cancellationToken);
        var loop = settings.Prefetch == 0 ? Task.CompletedTask : ConsumeQueueAsync(target, handler, stopping.Token);
        return Task.FromResult<IAsyncDisposable>(new Consumer(stopping, loop));
    }

    private static async Task ConsumeQueueAsync(MessageQueue queue, Func<Envelope, CancellationToken, Task<Outcome>> handler,
        CancellationToken stopping)
    {
        await Task.Yield();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var message = await queue.Ready.Reader.ReadAsync(stopping);
                await queue.DeliverAsync(message, handler, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The consumer or its owning transport stopped.
        }
    }

    public Task<int> CountAsync(string queue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_queues[queue].Dead.Count);
    }

    public Task<int> RedriveAsync(string queue, CancellationToken cancellationToken)
    {
        var target = _queues[queue];
        var pending = target.Dead.Count;
        var moved = 0;
        while (moved < pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!target.Dead.TryDequeue(out var message))
            {
                break;
            }
            target.Ready.Writer.TryWrite(message with { DeliveryCount = 0 });
            moved++;
        }
        return Task.FromResult(moved);
    }

    private sealed class Consumer(CancellationTokenSource stopping, Task loop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stopping.CancelAsync();
            await loop;
            stopping.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _stopping.Dispose();
    }
}
