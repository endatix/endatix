namespace Endatix.Messaging.Tests;

/// <summary>What the shared tests need from a transport: everything the product does, plus a way to send a broken body.</summary>
public interface ITestTransport : IMessagePublisher, IQueueSetup, IMessageConsumer, IDeadLetterAdmin, IAsyncDisposable
{
    /// <summary>Puts a body in a queue as it is, also one that is no CloudEvent, which the product never publishes.</summary>
    Task PublishRawAsync(string queue, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}
