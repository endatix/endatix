namespace Endatix.Messaging.RabbitMQ;

internal static class DeadLetterQueue
{
    internal static string For(string workQueue) => $"{workQueue}.dlq";
}
