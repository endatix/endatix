using System.Net;
using System.Net.Sockets;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>A port that accepts each connection and closes it at once, counting them, as a broker that refuses everyone.</summary>
internal sealed class ClosingListener : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private int _accepted;

    public ClosingListener()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Accepted => Volatile.Read(ref _accepted);

    public string ConnectionString => $"amqp://user:password@127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            using var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
            Interlocked.Increment(ref _accepted);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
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
