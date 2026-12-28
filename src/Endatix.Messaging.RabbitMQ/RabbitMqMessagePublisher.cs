using System.Text;
using System.Text.Json;
using System.Threading.Channels;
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

    /// <summary>AMQP carries the routing key and the message id as short strings.</summary>
    private const int MAX_SHORT_STRING_BYTES = 255;

    public bool CanPublish
    {
        get
        {
            connection.Connect();
            return !connection.Hold.IsHeld;
        }
    }

    public async Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        ArgumentNullException.ThrowIfNull(message);
        ThrowIfTooLong(queue, "The queue's name", nameof(queue));
        var outgoing = new Outgoing(queue, message, Write(message));
        ThrowIfTooLong(message.Id, "The event's id", nameof(message));
        connection.Connect();
        try
        {
            await SendAsync(outgoing, connection.Hold.Now(), cancellationToken);
        }
        catch (Exception exception) when (Problem(exception, connection.ConfirmTimeout, cancellationToken) is { } problem)
        {
            throw Failure(outgoing, problem, exception);
        }
    }

    // Read back as a consumer reads it, so an event every consumer would give up is refused here instead of confirmed.
    private static byte[] Write(CloudEvent message)
    {
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(message);
            CloudEvent.Read(body);
            return body;
        }
        catch (Exception exception) when (exception is InvalidMessageException or InvalidOperationException or JsonException)
        {
            throw new ArgumentException($"The event cannot be published, because a consumer could not read it: {exception.Message}",
                nameof(message), exception);
        }
    }

    private static void ThrowIfTooLong(string value, string what, string parameter)
    {
        if (Encoding.UTF8.GetByteCount(value) > MAX_SHORT_STRING_BYTES)
        {
            throw new ArgumentException($"{what} is longer than {MAX_SHORT_STRING_BYTES} bytes in UTF-8.", parameter);
        }
    }

    // Nothing is sent while RabbitMQ cannot take it, so a publish that gives up here leaves nothing behind.
    private async Task WhenReleasedAsync(Outgoing outgoing, long started, CancellationToken cancellationToken)
    {
        try
        {
            var left = connection.ConfirmTimeout - connection.Hold.Since(started);
            await connection.Hold.ReleasedAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            // The client's message for a failed open never says why, its innermost exception does.
            throw connection.OpenFailure is { } failure
                ? Failure(outgoing, $"the connection did not open for {connection.ConfirmTimeout} ({failure.GetBaseException().Message}), "
                    + "so nothing was sent", failure)
                : Failure(outgoing, $"RabbitMQ blocked publishing, or the connection was down or not yet open, for {connection.ConfirmTimeout}, "
                    + "so nothing was sent", exception);
        }
    }

    private async Task SendAsync(Outgoing outgoing, long started, CancellationToken cancellationToken)
    {
        var channel = await RentReleasedAsync(outgoing, started, cancellationToken);
        try
        {
            await ConfirmedAsync(channel, outgoing, cancellationToken);
        }
        finally
        {
            connection.Return(channel);
        }
    }

    // A block can start while a publish waits for a channel, so the hold is read again once it has one.
    private async Task<IChannel> RentReleasedAsync(Outgoing outgoing, long started, CancellationToken cancellationToken)
    {
        while (true)
        {
            await WhenReleasedAsync(outgoing, started, cancellationToken);
            var channel = await RentAsync(outgoing, cancellationToken);
            if (!connection.Hold.IsHeld)
            {
                return channel;
            }
            connection.Return(channel);
        }
    }

    private async Task<IChannel> RentAsync(Outgoing outgoing, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.RentAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw Failure(outgoing, $"no channel to publish on ({exception.Message}), so nothing was sent", exception);
        }
    }

    // While RabbitMQ blocks the connection it keeps what was sent and confirms it after the alarm, so a publish waits
    // through the block, and gets its full confirm timeout again from the last release. Only the deadline winning
    // cancels the publish.
    private async Task ConfirmedAsync(IChannel channel, Outgoing outgoing, CancellationToken cancellationToken)
    {
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var sent = connection.Hold.Now();
        try
        {
            var publish = channel.BasicPublishAsync("", outgoing.Queue, mandatory: true, Properties(outgoing.Message), outgoing.Body,
                giveUp.Token).AsTask();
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

    // A failed socket write completes the client's frame writer, so a publish written just then sees ChannelClosedException.
    internal static string? Problem(Exception exception, TimeSpan confirmTimeout, CancellationToken cancellationToken) => exception switch
    {
        PublishReturnException => "the queue does not exist",
        PublishException => "the queue refused it",
        OperationCanceledException when !cancellationToken.IsCancellationRequested =>
            $"no confirmation came within {confirmTimeout}",
        AlreadyClosedException or OperationInterruptedException or ChannelClosedException =>
            $"the channel or the connection closed ({exception.Message})",
        _ => null
    };

    private static MessageNotConfirmedException Failure(Outgoing outgoing, string problem, Exception exception) =>
        new($"RabbitMQ did not confirm the '{outgoing.Message.Type}' event {outgoing.Message.Id} in the queue '{outgoing.Queue}': {problem}.",
            exception);

    private sealed record Outgoing(string Queue, CloudEvent Message, byte[] Body);
}
