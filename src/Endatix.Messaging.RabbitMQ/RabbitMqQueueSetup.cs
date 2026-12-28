using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>Declares a work queue and its dead-letter queue <c>{name}.dlq</c>, then checks them as a consumer does.</summary>
/// <remarks>
/// It declares on the consumers' connection, which never publishes, so RabbitMQ keeps reading from it during a memory or
/// disk alarm. The check afterwards sees what a declare cannot: a policy that overrides an argument, and a broker too old.
/// </remarks>
internal sealed class RabbitMqQueueSetup(BrokerConnection connection, QueueSafetyCheck safety) : IQueueSetup
{
    private const int MAX_NAME_BYTES = 255;

    public async Task EnsureAsync(QueueDefinition queue, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ThrowIfNameTooLong(queue);
        // Before anything is created on a broker the consumers would then refuse.
        await safety.VerifyBrokerAsync(cancellationToken);
        try
        {
            await DeclareAsync(queue, cancellationToken);
        }
        catch (Exception exception) when (Problem(exception, cancellationToken) is { } problem)
        {
            throw new InvalidOperationException($"Cannot create the queue '{queue.Name}' or '{DeadLetterQueue.For(queue.Name)}': {problem}",
                exception);
        }
        await safety.VerifyAsync(queue.Name, queue.DeliveryLimit, cancellationToken);
    }

    // AMQP carries a queue name as a short string, and the dead letters' name is four bytes longer.
    private static void ThrowIfNameTooLong(QueueDefinition queue)
    {
        if (Encoding.UTF8.GetByteCount(DeadLetterQueue.For(queue.Name)) > MAX_NAME_BYTES)
        {
            throw new ArgumentException(
                $"The queue '{queue.Name}' cannot be created, because '{DeadLetterQueue.For(queue.Name)}' would be longer than "
                + $"{MAX_NAME_BYTES} bytes in UTF-8.", nameof(queue));
        }
    }

    private async Task DeclareAsync(QueueDefinition queue, CancellationToken cancellationToken)
    {
        // A refused declare closes its channel, so each call has one of its own.
        var channel = await connection.OpenChannelAsync(null, cancellationToken);
        try
        {
            await DeclareAsync(channel, new(DeadLetterQueue.For(queue.Name), QueueShape.DeadLetters.Arguments(queue.DeliveryLimit)), cancellationToken);
            await DeclareAsync(channel, new(queue.Name, QueueShape.WorkQueue(queue.Name).Arguments(queue.DeliveryLimit)), cancellationToken);
        }
        finally
        {
            await channel.DisposeAsync().AsTask().SucceedsWithinAsync(QueueReader.StopPatience);
        }
    }

    private static async Task DeclareAsync(IChannel channel, Declaration queue, CancellationToken cancellationToken)
    {
        try
        {
            await channel.QueueDeclareAsync(queue.Name, durable: true, exclusive: false, autoDelete: false, queue.Arguments,
                cancellationToken: cancellationToken);
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == Constants.PreconditionFailed)
        {
            throw new InvalidOperationException(
                $"The queue '{queue.Name}' already exists with other settings, so it is not used. RabbitMQ says: "
                + $"{exception.ShutdownReason.ReplyText}. Move its messages and delete it, or declare it as it is.", exception);
        }
    }

    // The client reports its own 20 s timeout as a cancellation.
    private static string? Problem(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        OperationInterruptedException { ShutdownReason: { ReplyCode: Constants.AccessRefused } reason } =>
            $"RabbitMQ refused the user ({reason.ReplyText}). Creating them needs 'configure' and 'read' on both queues, and "
            + "'write' on amq.default for the dead letters.",
        OperationInterruptedException or AlreadyClosedException or BrokerUnreachableException or TimeoutException =>
            $"RabbitMQ did not answer as expected ({exception.Message}).",
        OperationCanceledException when !cancellationToken.IsCancellationRequested =>
            $"RabbitMQ did not answer in time ({exception.Message}).",
        _ => null
    };

    private sealed record Declaration(string Name, Dictionary<string, object?> Arguments);
}
