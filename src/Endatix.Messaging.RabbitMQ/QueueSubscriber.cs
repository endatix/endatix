using Microsoft.Extensions.Logging;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Opens readers on one queue, and keeps trying while the broker or the queue is away.</summary>
internal sealed class QueueSubscriber(BrokerConnection connection, string queue, ILogger logger)
{
    private static readonly TimeSpan _pause = TimeSpan.FromSeconds(1);

    internal Task<QueueReader> OpenAsync(CancellationToken cancellationToken) =>
        QueueReader.OpenAsync(connection, queue, cancellationToken);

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
                logger.LogReceivingInterrupted(exception, queue, _pause);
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
                logger.LogReceivingAgain(queue);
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
