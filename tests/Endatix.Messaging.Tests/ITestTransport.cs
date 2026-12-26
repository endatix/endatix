namespace Endatix.Messaging.Tests;

/// <summary>What the shared tests need from a transport: receiving, plus the queue setup and publishing that products do not do here.</summary>
public interface ITestTransport : IMessageConsumer, IDeadLetterAdmin, IAsyncDisposable
{
    /// <summary>Creates the queues that do not exist yet.</summary>
    Task DeclareAsync(IReadOnlyList<TestQueue> queues, CancellationToken cancellationToken);

    /// <summary>Returns once every queue bound to the topic has accepted the body. A durable transport has stored it by then.</summary>
    /// <exception cref="UnroutableMessageException">No queue is bound to the topic.</exception>
    Task PublishAsync(string topic, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}

/// <summary>A queue as its owner creates it.</summary>
public sealed record TestQueue(string Name, IReadOnlyList<string> Topics, int DeliveryLimit);

public sealed class UnroutableMessageException(string topic) : Exception($"No queue is bound to topic '{topic}'.");
