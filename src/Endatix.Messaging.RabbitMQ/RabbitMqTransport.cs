using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Publishes persistent identifier messages and consumes quorum queues declared by the relay.</summary>
[Experimental("ENDATIX0007")]
public sealed class RabbitMqTransport(Uri endpoint, IMessageTopology? registry = null, HttpClient? management = null) : IMessageTransport, IDeadLetterAdmin
{
    private static readonly TimeSpan _confirmTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _defaultDeadline = TimeSpan.FromSeconds(10);
    private static readonly CreateChannelOptions _confirmations = new(true, true);
    private readonly ConnectionFactory _factory = new() { Uri = endpoint };
    private readonly ConcurrentDictionary<string, TimeSpan> _deadlines = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _publishing = new(1);
    private IChannel? _publisher;
    private IConnection? _connection;
    private bool _disposed;
    private int _declaring;
    private volatile bool _ready = management is null;

    private async Task<IConnection> ConnectAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _connection ??= await _factory.CreateConnectionAsync(token);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task DeclareAsync(IReadOnlyList<Subscription> topology, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _declaring, 1) != 0)
        {
            throw new InvalidOperationException("Topology declaration is already in progress.");
        }

        _ready = false;
        try
        {
            await VerifyBeforePublishingAsync(topology, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _declaring, 0);
        }
    }

    private async Task VerifyBeforePublishingAsync(IReadOnlyList<Subscription> topology, CancellationToken token)
    {
        await _publishing.WaitAsync(token);
        try
        {
            await DeclareAndVerifyAsync(topology, token);
            _ready = true;
        }
        finally
        {
            _publishing.Release();
        }
    }

    private async Task DeclareAndVerifyAsync(IReadOnlyList<Subscription> topology, CancellationToken cancellationToken)
    {
        var check = new QueuePolicyCheck(management ?? throw new InvalidOperationException("Relay startup requires a management API client."), _factory.VirtualHost);
        var connection = await ConnectAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        await RabbitMqTopology.DeclareAsync(channel, topology, cancellationToken);
        foreach (var subscription in topology)
        {
            _deadlines[subscription.Queue] = Deadline(subscription);
            await check.VerifyAsync(subscription, cancellationToken);
        }
    }

    private static TimeSpan Deadline(Subscription? subscription)
    {
        var deadline = subscription?.HandlerDeadline ?? default;
        if (deadline == default)
        {
            return _defaultDeadline;
        }

        if (deadline <= TimeSpan.Zero || deadline > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentOutOfRangeException(nameof(subscription), "Handler deadlines must be positive and no longer than 30 seconds.");
        }

        return deadline;
    }

    /// <inheritdoc/>
    public Task PublishAsync(Envelope message, CancellationToken cancellationToken) =>
        PublishAsync(RabbitMqTopology.EVENTS, RabbitMqEnvelope.Encode(message), cancellationToken);

    private async Task PublishAsync(string exchange, RabbitMqEnvelope message, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_confirmTimeout);
        await _publishing.WaitAsync(deadline.Token);
        try
        {
            if (!_ready)
            {
                throw new InvalidOperationException("Relay topology has not passed startup verification.");
            }
            await PublishConfirmedAsync(exchange, message, deadline.Token);
        }
        finally
        {
            _publishing.Release();
        }
    }

    private async Task PublishConfirmedAsync(string exchange, RabbitMqEnvelope message, CancellationToken token)
    {
        if (_publisher is not { IsOpen: true })
        {
            var connection = await ConnectAsync(token);
            _publisher = await connection.CreateChannelAsync(_confirmations, token);
        }
        try
        {
            await _publisher.BasicPublishAsync(exchange, message.RoutingKey, true, message.Properties, message.Body, token);
        }
        catch (PublishException ex) when (ex.IsReturn)
        {
            throw new UnroutableMessageException(message.RoutingKey);
        }
    }

    /// <inheritdoc/>
    public async Task<IAsyncDisposable> ConsumeAsync(ConsumerSettings settings, Func<Envelope, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(settings.Prefetch);
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.Prefetch == 0)
        {
            return PausedConsumer.Instance;
        }

        var deadline = _deadlines.TryGetValue(settings.Queue, out var declared) ? declared :
            Deadline(registry?.All.SingleOrDefault(item => item.Queue == settings.Queue));
        var consumer = new RabbitMqConsumer(await ConnectAsync(cancellationToken), settings, new(handler, deadline));
        await consumer.StartAsync(cancellationToken);
        return consumer;
    }

    /// <inheritdoc/>
    public async Task<int> CountAsync(string queue, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        return checked((int)await channel.MessageCountAsync(RabbitMqTopology.DeadLetterQueue(queue), cancellationToken));
    }

    /// <inheritdoc/>
    public async Task<int> RedriveAsync(string queue, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        var count = 0;
        while (await channel.BasicGetAsync(RabbitMqTopology.DeadLetterQueue(queue), false, cancellationToken) is { } delivery)
        {
            var message = RabbitMqEnvelope.Encode(RabbitMqEnvelope.Decode(delivery.BasicProperties, delivery.Body));
            await PublishAsync("", message with { RoutingKey = queue }, cancellationToken);
            await channel.BasicAckAsync(delivery.DeliveryTag, false, cancellationToken);
            count++;
        }
        return count;
    }

    /// <summary>Round-trips to the broker without declaring resources.</summary>
    public async Task CheckConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class PausedConsumer : IAsyncDisposable
    {
        internal static PausedConsumer Instance { get; } = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
