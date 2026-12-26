using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>
/// The connection every publish of a host shares, apart from the consumers' one: RabbitMQ stops reading from a connection
/// that publishes during a memory or disk alarm, and on the shared one that would hold up the consumers' answers. The first
/// use starts opening it, retrying until it opens, and the client recovers it by itself after a loss.
/// </summary>
/// <remarks>
/// Each publish has a channel to itself, so a channel the broker closes over one publish fails no other. At most
/// <see cref="MAX_CHANNELS"/> are open, well below RabbitMQ's 256 channels for each connection, and further publishes wait
/// for one to come back.
/// </remarks>
internal sealed class PublishingConnection : IAsyncDisposable
{
    /// <summary>How long a stop waits for RabbitMQ to answer the close, which a blocked broker does only after its alarm.</summary>
    internal static TimeSpan CloseTimeout { get; } = TimeSpan.FromSeconds(3);

    internal const int MAX_CHANNELS = 64;
    private static readonly CreateChannelOptions _confirming =
        new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);

    private readonly ConnectionFactory _factory;
    private readonly ILogger<PublishingConnection> _logger;
    private readonly ConcurrentQueue<IChannel> _idle = new();
    private readonly SemaphoreSlim _channels = new(MAX_CHANNELS);
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly TimeProvider _time;
    private Task<IConnection>? _opening;
    private volatile Exception? _openFailure;
    private bool _disposed;

    public PublishingConnection(IOptions<RabbitMqOptions> options, ILogger<PublishingConnection> logger, TimeProvider time)
    {
        _factory = new()
        {
            Uri = new(options.Value.ConnectionString),
            AutomaticRecoveryEnabled = true,
            // Nothing is declared on this connection, and the consumers' check must stay the only path to a queue.
            TopologyRecoveryEnabled = false,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(1),
            ClientProvidedName = "endatix-publishing"
        };
        ConfirmTimeout = options.Value.ConfirmTimeout;
        _logger = logger;
        _time = time;
        Hold = new(time);
        // Until a connection has opened, publishing is held as for a lost one.
        Hold.Lose();
    }

    internal PublishingHold Hold { get; }

    internal TimeSpan ConfirmTimeout { get; }

    internal int FreeChannels => _channels.CurrentCount;

    /// <summary>Why the connection did not open on the latest try, while it has never opened.</summary>
    internal Exception? OpenFailure => _openFailure;

    /// <summary>Starts opening the connection, unless it is open or opening.</summary>
    internal void Connect()
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _opening ??= OpenUntilConnectedAsync(_stopping.Token);
            }
        }
    }

    /// <summary>
    /// A channel on which each publish waits for the broker's confirmation, and an unroutable one fails. Give it back with
    /// <see cref="Return"/>.
    /// </summary>
    /// <exception cref="TimeoutException">No channel came back, or none opened, within the confirm timeout.</exception>
    internal async Task<IChannel> RentAsync(CancellationToken cancellationToken)
    {
        if (!await _channels.WaitAsync(ConfirmTimeout, cancellationToken))
        {
            throw new TimeoutException($"All {MAX_CHANNELS} publishing channels stayed busy for {ConfirmTimeout}.");
        }
        try
        {
            return TakeIdle() ?? await OpenChannelAsync(cancellationToken);
        }
        catch
        {
            _channels.Release();
            throw;
        }
    }

    // The client waits its own 20 s for a channel or a connection, whatever the token says.
    private async Task<IChannel> OpenChannelAsync(CancellationToken cancellationToken)
    {
        var opening = CreateChannelAsync(cancellationToken);
        try
        {
            return await opening.WaitAsync(ConfirmTimeout, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            _ = CloseWhenOpenAsync(opening);
            throw;
        }
    }

    // A channel can close while it waits, when RabbitMQ closes it or a recovery fails.
    private IChannel? TakeIdle()
    {
        while (_idle.TryDequeue(out var idle))
        {
            if (idle.IsOpen)
            {
                return idle;
            }
            CloseInBackground(idle);
        }
        return null;
    }

    /// <summary>Keeps an open channel for the next publish. One the broker closed is dropped.</summary>
    internal void Return(IChannel channel)
    {
        if (channel.IsOpen)
        {
            _idle.Enqueue(channel);
        }
        else
        {
            CloseInBackground(channel);
        }
        _channels.Release();
    }

    private async Task<IChannel> CreateChannelAsync(CancellationToken cancellationToken) =>
        await (await ConnectAsync()).CreateChannelAsync(_confirming, cancellationToken);

    private Task<IConnection> ConnectAsync()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _opening ??= OpenUntilConnectedAsync(_stopping.Token);
            return _opening;
        }
    }

    // The client recovers only a connection that once opened, so a broker that is down at the start is retried here.
    private async Task<IConnection> OpenUntilConnectedAsync(CancellationToken stopping)
    {
        var failedBefore = false;
        while (true)
        {
            try
            {
                return await OpenConnectionAsync(failedBefore, stopping);
            }
            catch (Exception exception) when (!stopping.IsCancellationRequested)
            {
                RecordFailure(exception, failedBefore);
                failedBefore = true;
                await Task.Delay(_factory.NetworkRecoveryInterval, _time, stopping);
            }
        }
    }

    // Only the first of a run of failures, so a broker that stays down does not log every second.
    private void RecordFailure(Exception exception, bool failedBefore)
    {
        _openFailure = exception;
        if (!failedBefore)
        {
            _logger.LogPublishingConnectionFailed(exception);
        }
    }

    private async Task<IConnection> OpenConnectionAsync(bool failedBefore, CancellationToken stopping)
    {
        var connection = await _factory.CreateConnectionAsync(stopping);
        connection.ConnectionShutdownAsync += OnShutdownAsync;
        connection.RecoverySucceededAsync += OnRecoveredAsync;
        connection.ConnectionBlockedAsync += OnBlockedAsync;
        connection.ConnectionUnblockedAsync += OnUnblockedAsync;
        _openFailure = null;
        // One that closed already is released by its recovery instead.
        if (connection.IsOpen)
        {
            Hold.Recover();
        }
        if (failedBefore)
        {
            _logger.LogPublishingConnectionRecovered();
        }
        return connection;
    }

    private Task OnShutdownAsync(object sender, ShutdownEventArgs args)
    {
        if (args.Initiator != ShutdownInitiator.Application)
        {
            Hold.Lose();
            _logger.LogPublishingConnectionLost(args.ReplyText);
        }
        return Task.CompletedTask;
    }

    private Task OnRecoveredAsync(object sender, AsyncEventArgs args)
    {
        Hold.Recover();
        _logger.LogPublishingConnectionRecovered();
        return Task.CompletedTask;
    }

    private Task OnBlockedAsync(object sender, ConnectionBlockedEventArgs args)
    {
        Hold.Block();
        _logger.LogPublishingBlocked(args.Reason);
        return Task.CompletedTask;
    }

    private Task OnUnblockedAsync(object sender, AsyncEventArgs args)
    {
        Hold.Unblock();
        _logger.LogPublishingUnblocked();
        return Task.CompletedTask;
    }

    /// <summary>Closes the connection, which closes its channels, waiting at most <see cref="CloseTimeout"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        Task<IConnection>? opening;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            opening = _opening;
        }
        await _stopping.CancelAsync();
        await CloseAsync(opening);
    }

    private async Task CloseAsync(Task<IConnection>? opening)
    {
        if (opening is { IsCompletedSuccessfully: true })
        {
            await opening.Result.DisposeAsync().AsTask().SucceedsWithinAsync(CloseTimeout);
            _stopping.Dispose();
        }
        else
        {
            _ = StopOpeningAsync(opening);
        }
    }

    // The opening may still use the token until it ends.
    private async Task StopOpeningAsync(Task<IConnection>? opening)
    {
        await CloseWhenOpenAsync(opening);
        _stopping.Dispose();
    }

    private static void CloseInBackground(IChannel channel) => channel.DisposeAsync().AsTask().Observe();

    private static async Task CloseWhenOpenAsync<T>(Task<T>? opening) where T : IAsyncDisposable
    {
        if (opening is null)
        {
            return;
        }
        try
        {
            await using var late = await opening;
        }
        catch (Exception)
        {
            // It never opened, so there is nothing to close.
        }
    }
}
