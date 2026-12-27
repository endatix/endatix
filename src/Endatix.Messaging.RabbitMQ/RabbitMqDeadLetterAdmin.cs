using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Counts and sends back the dead letters of a queue, which RabbitMQ keeps in the queue <c>{queue}.dlq</c>.</summary>
internal sealed class RabbitMqDeadLetterAdmin(BrokerConnection connection, QueueSafetyCheck safety) : IDeadLetterAdmin
{
    private static readonly CreateChannelOptions _confirming =
        new(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);

    public async Task<int> CountAsync(string queue, CancellationToken cancellationToken)
    {
        await using var channel = await connection.OpenChannelAsync(null, cancellationToken);
        return checked((int)await channel.MessageCountAsync(DeadLetterQueue.For(queue), cancellationToken));
    }

    public async Task<int> RedriveAsync(string queue, CancellationToken cancellationToken)
    {
        await safety.VerifyAsync(queue, deliveryLimit: null, cancellationToken);
        var publishing = await connection.OpenForPublishingAsync(cancellationToken);
        try
        {
            return await SendBackAsync(publishing, queue, cancellationToken);
        }
        finally
        {
            await publishing.DisposeAsync().AsTask().SucceedsWithinAsync(QueueReader.StopPatience);
        }
    }

    private static async Task<int> SendBackAsync(IConnection publishing, string queue, CancellationToken cancellationToken)
    {
        var deadLetterQueue = DeadLetterQueue.For(queue);
        var channel = await publishing.CreateChannelAsync(_confirming, cancellationToken);
        // Only what is waiting now: a message that fails again meanwhile would otherwise go round without end.
        var waiting = await channel.MessageCountAsync(deadLetterQueue, cancellationToken);
        var redrive = new DeadLetterPublisher(channel, queue);
        var moved = 0;
        while (moved < waiting && await channel.BasicGetAsync(deadLetterQueue, autoAck: false, cancellationToken) is { } letter)
        {
            // When this throws, the letter is still unsettled, and closing the connection puts it back.
            await redrive.PublishAsync(letter, cancellationToken);
            await channel.BasicAckAsync(letter.DeliveryTag, multiple: false, CancellationToken.None);
            moved++;
        }
        // Waits until the broker has handled the last removal, or a closing connection could lose it.
        await channel.DisposeAsync().AsTask().SucceedsWithinAsync(QueueReader.StopPatience);
        return moved;
    }
}
