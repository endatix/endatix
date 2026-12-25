using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Opens readers on one queue, and keeps trying while the broker or the queue is away.</summary>
internal sealed class QueueSubscriber(Func<CancellationToken, Task<IChannel>> openChannel, Subscription subscription, ILogger logger)
{
    private static readonly TimeSpan _pause = TimeSpan.FromSeconds(1);

    /// <summary>Opens a reader. After a cancellation it still waits a little, so that a subscription is not cut off halfway.</summary>
    internal async Task<QueueReader> OpenAsync(CancellationToken cancellationToken)
    {
        var opening = OpenReaderAsync(cancellationToken);
        using var patience = new CancellationTokenSource();
        await using var onCancel = cancellationToken.Register(() => patience.CancelAfter(QueueReader.StopPatience));
        try
        {
            return await opening.WaitAsync(patience.Token);
        }
        catch (OperationCanceledException)
        {
            _ = CloseWhenOpenAsync(opening);
            throw;
        }
    }

    private async Task<QueueReader> OpenReaderAsync(CancellationToken cancellationToken) =>
        await QueueReader.OpenAsync(await openChannel(cancellationToken), subscription, cancellationToken);

    private static async Task CloseWhenOpenAsync(Task<QueueReader> opening)
    {
        try
        {
            await using var late = await opening;
        }
        catch (Exception)
        {
            // It never opened, so there is nothing to close.
        }
    }

    /// <summary>Opens the next reader after one ended. Returns <see langword="null"/> once the consumer stops.</summary>
    internal async Task<QueueReader?> ReopenAsync(CancellationToken stopping)
    {
        try
        {
            return await OpenAsync(stopping);
        }
        catch (Exception exception)
        {
            if (!stopping.IsCancellationRequested)
            {
                logger.LogReceivingInterrupted(exception, subscription.Queue, _pause);
            }
            return await KeepTryingAsync(stopping);
        }
    }

    private async Task<QueueReader?> KeepTryingAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await Task.Delay(_pause, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try
            {
                var reader = await OpenAsync(stopping);
                logger.LogReceivingAgain(subscription.Queue);
                return reader;
            }
            catch (Exception)
            {
                // The first failure is in the log. One line a second for every free slot would bury it.
            }
        }
        return null;
    }
}
