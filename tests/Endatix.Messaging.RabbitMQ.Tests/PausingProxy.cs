using System.Net;
using System.Net.Sockets;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>
/// Forwards TCP connections to the broker until paused, then holds every byte, as a broker whose connection stays open but
/// stops answering. Only this port is affected; the management API keeps working.
/// </summary>
internal sealed class PausingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<TcpClient> _clients = [];
    private readonly Task _accepting;
    private readonly string _host;
    private readonly int _port;
    private volatile bool _paused;

    public PausingProxy(string host, int port)
    {
        (_host, _port) = (host, port);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Pause() => _paused = true;

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            var broker = new TcpClient();
            await broker.ConnectAsync(_host, _port, _stopping.Token);
            lock (_clients)
            {
                _clients.AddRange([client, broker]);
            }
            _ = PumpAsync(client.GetStream(), broker.GetStream());
            _ = PumpAsync(broker.GetStream(), client.GetStream());
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[8192];
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, _stopping.Token)) > 0)
            {
                await UnpausedAsync();
                await to.WriteAsync(buffer.AsMemory(0, read), _stopping.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // One side closed, or the proxy stopped.
        }
    }

    private async Task UnpausedAsync()
    {
        while (_paused)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), _stopping.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        lock (_clients)
        {
            _clients.ForEach(client => client.Dispose());
        }
        try
        {
            await _accepting;
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException)
        {
            // The accept loop ends this way.
        }
        _stopping.Dispose();
    }
}
