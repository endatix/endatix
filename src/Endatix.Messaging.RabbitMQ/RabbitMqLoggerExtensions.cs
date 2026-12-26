using Microsoft.Extensions.Logging;

namespace Endatix.Messaging.RabbitMQ;

internal static partial class RabbitMqLoggerExtensions
{
    [LoggerMessage(
        EventName = "MessageUnreadable",
        Level = LogLevel.Warning,
        Message = "Gave up a message from the queue {Queue}: {Reason}")]
    internal static partial void LogMessageUnreadable(this ILogger logger, string queue, string reason);

    [LoggerMessage(
        EventName = "MessageGivenUp",
        Level = LogLevel.Warning,
        Message = "Gave up the message {MessageId} from the queue {Queue}: {Reason}")]
    internal static partial void LogMessageGivenUp(this ILogger logger, string messageId, string queue, string? reason);

    [LoggerMessage(
        EventName = "MessageDeadlineMissed",
        Level = LogLevel.Warning,
        Message = "The handler of the message {MessageId} from the queue {Queue} missed its deadline of {Deadline}. The message goes back to the queue. Failed deliveries before: {DeliveryCount}")]
    internal static partial void LogDeadlineMissed(this ILogger logger, string messageId, string queue, TimeSpan deadline, int deliveryCount);

    [LoggerMessage(
        EventName = "MessageHandlerFailed",
        Level = LogLevel.Warning,
        Message = "The handler of the message {MessageId} from the queue {Queue} failed. The message goes back to the queue. Failed deliveries before: {DeliveryCount}")]
    internal static partial void LogHandlerFailed(this ILogger logger, Exception exception, string messageId, string queue, int deliveryCount);

    [LoggerMessage(
        EventName = "ConnectionLost",
        Level = LogLevel.Warning,
        Message = "Lost the connection to RabbitMQ: {Reason}. Every message in hand is delivered again, which counts towards its delivery limit")]
    internal static partial void LogConnectionLost(this ILogger logger, string reason);

    [LoggerMessage(
        EventName = "ReceivingInterrupted",
        Level = LogLevel.Warning,
        Message = "Cannot receive from the queue {Queue}. Trying again every {Pause}")]
    internal static partial void LogReceivingInterrupted(this ILogger logger, Exception exception, string queue, TimeSpan pause);

    [LoggerMessage(
        EventName = "ReceivingAgain",
        Level = LogLevel.Information,
        Message = "Receiving from the queue {Queue} again")]
    internal static partial void LogReceivingAgain(this ILogger logger, string queue);

    [LoggerMessage(
        EventName = "PublishingConnectionLost",
        Level = LogLevel.Warning,
        Message = "Lost the publishing connection to RabbitMQ: {Reason}. Publishes wait for it up to their confirm timeout")]
    internal static partial void LogPublishingConnectionLost(this ILogger logger, string reason);

    [LoggerMessage(
        EventName = "PublishingConnectionFailed",
        Level = LogLevel.Warning,
        Message = "Could not open the publishing connection to RabbitMQ: {Reason}. It is tried again every second, and publishes wait for it up to their confirm timeout")]
    internal static partial void LogPublishingConnectionFailed(this ILogger logger, string reason);

    [LoggerMessage(
        EventName = "PublishingConnectionRecovered",
        Level = LogLevel.Information,
        Message = "The publishing connection to RabbitMQ is back")]
    internal static partial void LogPublishingConnectionRecovered(this ILogger logger);

    [LoggerMessage(
        EventName = "PublishingBlocked",
        Level = LogLevel.Warning,
        Message = "RabbitMQ blocks publishing: {Reason}. Publishes wait for it up to their confirm timeout, and those already sent until it unblocks")]
    internal static partial void LogPublishingBlocked(this ILogger logger, string reason);

    [LoggerMessage(
        EventName = "PublishingUnblocked",
        Level = LogLevel.Information,
        Message = "RabbitMQ unblocked publishing")]
    internal static partial void LogPublishingUnblocked(this ILogger logger);
}
