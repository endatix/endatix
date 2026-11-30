using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ;

internal sealed class RabbitMqConsumer(IConnection connection, ConsumerSettings settings, DeliveryHandler handler) : IAsyncDisposable
{
    private CancellationTokenSource? _stop;
    private Task? _lifetime;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task StartAsync(CancellationToken token)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _lifetime = RunAsync(_stop.Token);
        try
        {
            await _started.Task.WaitAsync(token);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await SubscribeUntilCancelledAsync(token);
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _started.TrySetCanceled(token);
        }
        catch (Exception error) when (_started.TrySetException(error))
        {
            // StartAsync observes an initial registration failure.
        }
    }

    private async Task SubscribeUntilCancelledAsync(CancellationToken token)
    {
        var prefetch = (ushort)Math.Min(settings.Prefetch, ushort.MaxValue);
        try
        {
            await using var channel = await connection.CreateChannelAsync(new(false, false, consumerDispatchConcurrency: prefetch), token);
            await channel.BasicQosAsync(0, prefetch, false, token);
            await ReceiveUntilCancelledAsync(channel, token);
        }
        catch (OperationInterruptedException) when (_started.Task.IsCompletedSuccessfully && !token.IsCancellationRequested)
        {
            // A cancelled queue may still be absent while the relay restores its topology.
        }
    }

    private async Task ReceiveUntilCancelledAsync(IChannel channel, CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.UnregisteredAsync += (_, _) =>
        {
            // Network recovery owns disconnections. Only replace a live, cancelled consumer.
            if (connection.IsOpen && channel.IsOpen)
            {
                cancelled.TrySetResult();
            }

            return Task.CompletedTask;
        };
        consumer.ReceivedAsync += (_, delivery) => handler.HandleAsync(channel, delivery, token);
        await channel.BasicConsumeAsync(settings.Queue, false, consumer, token);
        _started.TrySetResult();
        await cancelled.Task.WaitAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        var stop = Interlocked.Exchange(ref _stop, null);
        if (stop is null)
        {
            return;
        }

        using (stop)
        {
            await stop.CancelAsync();
            if (_lifetime is not null)
            {
                await _lifetime;
            }
        }
    }
}

internal sealed class DeliveryHandler(Func<Envelope, CancellationToken, Task<Outcome>> handler, TimeSpan timeout)
{
    internal async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken token)
    {
        var outcome = await GetOutcomeAsync(delivery, token);
        if (token.IsCancellationRequested)
        {
            return;
        }

        if (outcome == Outcome.Ack)
        {
            await channel.BasicAckAsync(delivery.DeliveryTag, false, token);
        }
        else
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, outcome == Outcome.Retry, token);
        }
    }

    private async Task<Outcome> GetOutcomeAsync(BasicDeliverEventArgs delivery, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var message = RabbitMqEnvelope.Decode(delivery.BasicProperties, delivery.Body);
            var handlerToken = deadline.Token;
            return await Task.Run(() => handler(message, handlerToken), handlerToken).WaitAsync(handlerToken);
        }
        catch (Exception)
        {
            return Outcome.Retry;
        }
    }
}
