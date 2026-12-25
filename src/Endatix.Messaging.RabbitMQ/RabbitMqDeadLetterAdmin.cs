using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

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
        await safety.VerifyAsync(queue, cancellationToken);
        var deadLetterQueue = DeadLetterQueue.For(queue);
        await using var channel = await connection.OpenChannelAsync(_confirming, cancellationToken);
        // Only what is waiting now: a message that fails again meanwhile would otherwise go round without end.
        var waiting = await channel.MessageCountAsync(deadLetterQueue, cancellationToken);
        var redrive = new DeadLetterPublisher(channel, queue);
        var moved = 0;
        while (moved < waiting && await channel.BasicGetAsync(deadLetterQueue, autoAck: false, cancellationToken) is { } letter)
        {
            // When this throws, the letter is still unsettled, and closing the channel puts it back.
            await redrive.PublishAsync(letter, cancellationToken);
            await channel.BasicAckAsync(letter.DeliveryTag, multiple: false, CancellationToken.None);
            moved++;
        }
        return moved;
    }
}
