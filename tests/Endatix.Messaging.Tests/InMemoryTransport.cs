using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Endatix.Messaging.Tests;

internal sealed class InMemoryTransport : ITestTransport
{
    private readonly ConcurrentDictionary<string, MessageQueue> _queues = new();
    private readonly CancellationTokenSource _stopping = new();

    public Task DeclareAsync(IReadOnlyList<TestQueue> queues, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var queue in queues)
        {
            _queues.TryAdd(queue.Name, new MessageQueue(queue));
        }
        return Task.CompletedTask;
    }

    public Task PublishAsync(string topic, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queues = _queues.Values.Where(queue => queue.IsBoundTo(topic)).ToArray();
        if (queues.Length == 0)
        {
            throw new UnroutableMessageException(topic);
        }
        foreach (var queue in queues)
        {
            queue.Add(body.ToArray());
        }
        return Task.CompletedTask;
    }

    public Task<IAsyncDisposable> ConsumeAsync(Subscription subscription, Func<Delivery, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queue = _queues[subscription.Queue];
        var stopping = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        var slots = Enumerable.Range(0, subscription.FreeSlots)
            .Select(_ => queue.ConsumeAsync(subscription.HandlerDeadline, handler, stopping.Token));
        return Task.FromResult<IAsyncDisposable>(new Consumer(stopping, Task.WhenAll(slots)));
    }

    public Task<int> CountAsync(string queue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_queues[queue].DeadCount);
    }

    public Task<int> RedriveAsync(string queue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_queues[queue].Redrive());
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _stopping.Dispose();
    }

    private sealed class Consumer(CancellationTokenSource stopping, Task slots) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await stopping.CancelAsync();
            await slots;
            stopping.Dispose();
        }
    }

    private sealed class MessageQueue(TestQueue settings)
    {
        private readonly Channel<Stored> _ready = Channel.CreateUnbounded<Stored>();
        private readonly ConcurrentQueue<Stored> _dead = new();

        public int DeadCount => _dead.Count;

        public bool IsBoundTo(string topic) => settings.Topics.Contains(topic);

        public void Add(byte[] body) => _ready.Writer.TryWrite(new(body, 0));

        public int Redrive()
        {
            var waiting = _dead.Count;
            var moved = 0;
            while (moved < waiting && _dead.TryDequeue(out var dead))
            {
                Add(dead.Body);
                moved++;
            }
            return moved;
        }

        public async Task ConsumeAsync(TimeSpan handlerDeadline, Func<Delivery, CancellationToken, Task<Outcome>> handler,
            CancellationToken stopping)
        {
            await Task.Yield();
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    var stored = await _ready.Reader.ReadAsync(stopping);
                    using var deadline = new CancellationTokenSource(handlerDeadline);
                    using var handlerToken = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopping);
                    var answer = Task.Run(
                        () => handler(new(CloudEvent.Read(stored.Body), stored.DeliveryCount), handlerToken.Token), CancellationToken.None);
                    Settle(stored, await OutcomeAsync(answer, deadline.Token), stopping.IsCancellationRequested);
                    await Task.WhenAny(answer).WaitAsync(stopping);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // The consumer or its transport stopped.
            }
        }

        private static async Task<Outcome> OutcomeAsync(Task<Outcome> answer, CancellationToken deadline)
        {
            try
            {
                return await answer.WaitAsync(deadline);
            }
            catch (InvalidMessageException invalid)
            {
                return Outcome.GiveUp(invalid.Message);
            }
            catch (Exception)
            {
                return Outcome.TryAgain;
            }
        }

        private void Settle(Stored stored, Outcome outcome, bool isStopping)
        {
            if (outcome.Kind == OutcomeKind.Done)
            {
                return;
            }
            if (outcome.Kind == OutcomeKind.TryAgain && isStopping)
            {
                _ready.Writer.TryWrite(stored);
                return;
            }
            if (outcome.Kind == OutcomeKind.TryAgain && stored.DeliveryCount < settings.DeliveryLimit)
            {
                _ready.Writer.TryWrite(stored with { DeliveryCount = stored.DeliveryCount + 1 });
                return;
            }
            _dead.Enqueue(stored);
        }

        private sealed record Stored(byte[] Body, int DeliveryCount);
    }
}
