using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Endatix.Messaging.Tests;

internal sealed class InMemoryTransport : ITestTransport
{
    private readonly ConcurrentDictionary<string, MessageQueue> _queues = new();
    private readonly CancellationTokenSource _stopping = new();

    public bool CanPublish => true;

    public Task EnsureAsync(QueueDefinition queue, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var existing = _queues.GetOrAdd(queue.Name, _ => new MessageQueue(queue));
        return existing.Definition == queue
            ? Task.CompletedTask
            : throw new InvalidOperationException($"The queue '{queue.Name}' already exists with other settings.");
    }

    public Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken)
    {
        ThrowIfTooLong(queue, nameof(queue));
        byte[] body;
        try
        {
            body = JsonSerializer.SerializeToUtf8Bytes(message);
            CloudEvent.Read(body);
        }
        catch (Exception invalid) when (invalid is InvalidMessageException or InvalidOperationException or JsonException)
        {
            throw new ArgumentException(invalid.Message, nameof(message), invalid);
        }
        ThrowIfTooLong(message.Id, nameof(message));
        return PublishRawAsync(queue, body, cancellationToken);
    }

    // The limit RabbitMQ has, so that both transports refuse the same events.
    private static void ThrowIfTooLong(string value, string parameter)
    {
        if (Encoding.UTF8.GetByteCount(value) > 255)
        {
            throw new ArgumentException("Longer than 255 bytes in UTF-8.", parameter);
        }
    }

    public Task PublishRawAsync(string queue, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_queues.TryGetValue(queue, out var target))
        {
            throw new MessageNotConfirmedException($"The queue '{queue}' does not exist.");
        }
        target.Add(body.ToArray());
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
        }
    }

    private sealed class MessageQueue(QueueDefinition settings)
    {
        public QueueDefinition Definition => settings;

        private readonly Channel<Stored> _ready = Channel.CreateUnbounded<Stored>();
        private readonly ConcurrentQueue<Stored> _dead = new();

        public int DeadCount => _dead.Count;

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
