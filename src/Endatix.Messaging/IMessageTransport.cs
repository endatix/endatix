using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Routes each publish independently, including repeated message IDs.</summary>
[Experimental("ENDATIX0007")]
public interface IMessagePublisher
{
    /// <summary>Waits a bounded time for acceptance by every bound queue. Durable transports confirm persistence before returning.</summary>
    /// <exception cref="UnroutableMessageException">The topic has no bound queues.</exception>
    Task PublishAsync(Envelope message, CancellationToken cancellationToken);
}

/// <summary>Receives deliveries from one subscription.</summary>
[Experimental("ENDATIX0007")]
public interface IMessageConsumer
{
    /// <summary>Limits outstanding deliveries to prefetch, chosen by the caller from its free slots.
    /// Handler failures request counted redelivery. Dispose the handle to stop the consumer.</summary>
    Task<IAsyncDisposable> ConsumeAsync(ConsumerSettings settings, Func<Envelope, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken);
}

/// <summary>The complete set of subscriptions, including queues whose consumers are offline.</summary>
[Experimental("ENDATIX0007")]
public interface IMessageTopology
{
    /// <summary>Subscriptions declared together at relay startup.</summary>
    IReadOnlyList<Subscription> All { get; }
}

/// <summary>Connection owned by a host. Product publishers and consumers use the narrower interfaces.</summary>
[Experimental("ENDATIX0007")]
public interface IMessageTransport : IMessagePublisher, IMessageConsumer, IAsyncDisposable
{
    /// <summary>Idempotently declares the complete topology supplied by the relay host.</summary>
    Task DeclareAsync(IReadOnlyList<Subscription> topology, CancellationToken cancellationToken);
}

/// <summary>Inspect or return dead letters for one subscription.</summary>
[Experimental("ENDATIX0007")]
public interface IDeadLetterAdmin
{
    /// <summary>Returns the number of dead letters waiting for redrive.</summary>
    Task<int> CountAsync(string queue, CancellationToken cancellationToken);

    /// <summary>Returns dead letters to their original queue with ID, topic and headers intact.
    /// Removes each dead letter only after acceptance and returns the number moved.</summary>
    Task<int> RedriveAsync(string queue, CancellationToken cancellationToken);
}
