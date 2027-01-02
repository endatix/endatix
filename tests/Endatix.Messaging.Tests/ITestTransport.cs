namespace Endatix.Messaging.Tests;

/// <summary>What the shared tests need from a transport: everything the product does, plus what only infrastructure does.</summary>
public interface ITestTransport : IMessagePublisher, IMessageConsumer, IDeadLetterAdmin, IAsyncDisposable
{
    /// <summary>Creates the work queue and its dead letters as infrastructure does, because the product never creates queues.</summary>
    Task CreateQueueAsync(TestQueue queue, CancellationToken cancellationToken);

    /// <summary>Puts a body in a queue as it is, also one that is no CloudEvent, which the product never publishes.</summary>
    Task PublishRawAsync(string queue, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}
