using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>The one connection a host shares. It is opened when first needed, and again after it was lost.</summary>
internal sealed class BrokerConnection(IOptions<RabbitMqOptions> options, ILogger<BrokerConnection> logger) : IAsyncDisposable
{
    // Each reader reopens itself after any loss, so the client's own recovery would subscribe a second time.
    private readonly ConnectionFactory _factory = new()
    {
        Uri = new(options.Value.ConnectionString),
        AutomaticRecoveryEnabled = false,
        TopologyRecoveryEnabled = false
    };

    private readonly SemaphoreSlim _gate = new(1);
    private IConnection? _connection;
    private bool _disposed;

    internal async Task<IChannel> OpenChannelAsync(CreateChannelOptions? channelOptions, CancellationToken cancellationToken)
    {
        var connection = await OpenAsync(cancellationToken);
        return await connection.CreateChannelAsync(channelOptions, cancellationToken);
    }

    private async Task<IConnection> OpenAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is not { IsOpen: true })
            {
                await CloseAsync();
                _connection = await _factory.CreateConnectionAsync(cancellationToken);
                _connection.ConnectionShutdownAsync += LogLossAsync;
            }
            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task LogLossAsync(object sender, ShutdownEventArgs reason)
    {
        if (reason.Initiator != ShutdownInitiator.Application)
        {
            logger.LogConnectionLost(reason.ReplyText);
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            await CloseAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CloseAsync()
    {
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync();
        }
    }
}
