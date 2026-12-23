using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Receives messages from existing queues.</summary>
[Experimental("ENDATIX0015")]
public interface IMessageConsumer
{
    /// <summary>
    /// Starts receiving from one queue. At most <see cref="Subscription.FreeSlots"/> deliveries are unsettled at a
    /// time. To change that number, dispose the returned consumer and start another.
    /// </summary>
    /// <remarks>
    /// A body that is not a valid CloudEvent goes to the dead letters without reaching the handler. A handler that
    /// throws <see cref="InvalidMessageException"/> gives the delivery up with that reason. Any other exception, and
    /// a missed <see cref="Subscription.HandlerDeadline"/>, is <see cref="Outcome.TryAgain"/>. The consumer logs the
    /// reason of every delivery it gives up.
    /// <para>
    /// Disposing the returned consumer stops it and cancels the handler's token. A delivery not yet settled goes back
    /// to its queue. Stopping never sends it to the dead letters, even when it has reached the delivery limit.
    /// </para>
    /// </remarks>
    /// <param name="subscription">The queue to read, and how.</param>
    /// <param name="handler">Handles one delivery. Its token is cancelled at the deadline and when the consumer stops.</param>
    /// <param name="cancellationToken">Cancels the start only. Once started, the consumer runs until it is disposed.</param>
    /// <returns>The running consumer. Dispose it to stop.</returns>
    Task<IAsyncDisposable> ConsumeAsync(Subscription subscription, Func<Delivery, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken);
}
