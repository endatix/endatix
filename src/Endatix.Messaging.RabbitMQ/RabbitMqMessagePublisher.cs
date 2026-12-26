using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>
/// Publishes through the default exchange straight to the queue, as mandatory and persistent, and waits for the
/// confirmation. Mandatory alone tells only that no queue took the message, so each queue gets a publish of its own.
/// </summary>
internal sealed class RabbitMqMessagePublisher(PublishingConnection connection) : IMessagePublisher
{
    internal const string CONTENT_TYPE = "application/cloudevents+json";

    public async Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentNullException.ThrowIfNull(message);
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        try
        {
            await WhenReleasedAsync(queue, message, cancellationToken);
            var channel = await connection.RentAsync(cancellationToken);
            try
            {
                await ConfirmedAsync(channel, queue, Properties(message), body, cancellationToken);
            }
            finally
            {
                connection.Return(channel);
            }
        }
        catch (Exception exception) when (Problem(exception, cancellationToken) is { } problem)
        {
            throw Failure(queue, message, problem, exception);
        }
    }

    private static MessageNotConfirmedException Failure(string queue, CloudEvent message, string problem, Exception exception) =>
        new($"RabbitMQ did not confirm the '{message.Type}' event {message.Id} in the queue '{queue}': {problem}.", exception);

    // Nothing is sent while RabbitMQ cannot take it, so a publish that gives up here leaves nothing behind.
    private async Task WhenReleasedAsync(string queue, CloudEvent message, CancellationToken cancellationToken)
    {
        try
        {
            await connection.Hold.ReleasedAsync(connection.ConfirmTimeout, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw Failure(queue, message,
                $"RabbitMQ blocked publishing, or the connection was down, for {connection.ConfirmTimeout}, so nothing was sent", exception);
        }
    }

    // While RabbitMQ blocks the connection it keeps what was sent and confirms it after the alarm, so a publish waits
    // through the block, and gets its full confirm timeout again from the last release. Only the deadline winning
    // cancels the publish.
    private async Task ConfirmedAsync(IChannel channel, string queue, BasicProperties properties, byte[] body,
        CancellationToken cancellationToken)
    {
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sent = connection.Hold.Now();
        try
        {
            var publish = channel.BasicPublishAsync("", queue, mandatory: true, properties, body, giveUp.Token).AsTask();
            var deadline = connection.Hold.GiveUpAfterAsync(sent, connection.ConfirmTimeout, giveUp.Token);
            if (await Task.WhenAny(publish, deadline) == deadline)
            {
                await giveUp.CancelAsync();
            }
            await publish;
        }
        finally
        {
            await giveUp.CancelAsync();
        }
    }

    private static BasicProperties Properties(CloudEvent message) => new()
    {
        ContentType = CONTENT_TYPE,
        DeliveryMode = DeliveryModes.Persistent,
        MessageId = message.Id
    };

    private string? Problem(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        PublishReturnException => "the queue does not exist",
        PublishException => "the queue refused it",
        TimeoutException => $"no channel opened within {connection.ConfirmTimeout}, so nothing was sent",
        OperationCanceledException when !cancellationToken.IsCancellationRequested =>
            $"no confirmation came within {connection.ConfirmTimeout}",
        AlreadyClosedException or OperationInterruptedException or BrokerUnreachableException =>
            $"the channel or the connection closed ({exception.Message})",
        _ => null
    };
}
