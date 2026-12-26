using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Declares a work queue and its dead-letter queue, then checks them as a consumer does.</summary>
/// <remarks>
/// It declares on the consumers' connection, which never publishes, so RabbitMQ keeps reading from it during a memory or
/// disk alarm. The check afterwards sees what a declare cannot: a policy that overrides an argument, and a broker too old.
/// </remarks>
internal sealed class RabbitMqQueueSetup(BrokerConnection connection, QueueSafetyCheck safety) : IQueueSetup
{
    public async Task EnsureAsync(QueueDefinition queue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queue);
        // Before anything is created on a broker the consumers would then refuse.
        await safety.VerifyBrokerAsync(cancellationToken);
        // A refused declare closes its channel, so each call has one of its own.
        var channel = await connection.OpenChannelAsync(null, cancellationToken);
        try
        {
            await DeclareAsync(channel, DeadLetterQueue.For(queue.Name), QueueShape.DeadLetters, queue.DeliveryLimit, cancellationToken);
            await DeclareAsync(channel, queue.Name, QueueShape.WorkQueue(queue.Name), queue.DeliveryLimit, cancellationToken);
        }
        finally
        {
            await channel.DisposeAsync().AsTask().SucceedsWithinAsync(QueueReader.StopPatience);
        }
        await safety.VerifyAsync(queue.Name, cancellationToken);
    }

    private static async Task DeclareAsync(IChannel channel, string queue, QueueShape shape, int deliveryLimit,
        CancellationToken cancellationToken)
    {
        try
        {
            await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, shape.Arguments(deliveryLimit),
                cancellationToken: cancellationToken);
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == Constants.PreconditionFailed)
        {
            throw new InvalidOperationException(
                $"The queue '{queue}' already exists with other settings, so it is not used. RabbitMQ says: "
                + $"{exception.ShutdownReason.ReplyText}. Move its messages and delete it, or declare it as it is.", exception);
        }
    }
}
