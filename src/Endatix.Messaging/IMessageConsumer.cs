using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Receives messages from existing queues.</summary>
[Experimental("ENDATIX0012")]
public interface IMessageConsumer
{
    /// <summary>
    /// Starts receiving from one queue. At most <see cref="Subscription.FreeSlots"/> deliveries are with the
    /// handler at a time. To change that number, dispose the returned consumer and start another.
    /// </summary>
    /// <remarks>
    /// A body that is not a valid CloudEvent goes to the dead letters without reaching the handler. A handler that
    /// throws <see cref="InvalidMessageException"/> gives the delivery up; any other exception, and a missed
    /// <see cref="Subscription.HandlerDeadline"/>, is <see cref="Outcome.TryAgain"/>.
    /// </remarks>
    Task<IAsyncDisposable> ConsumeAsync(Subscription subscription, Func<Delivery, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken);
}
