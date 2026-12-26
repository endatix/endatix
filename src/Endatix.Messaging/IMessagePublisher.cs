using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Puts events in existing queues. One instance serves any number of concurrent callers.</summary>
[Experimental("ENDATIX0015")]
public interface IMessagePublisher
{
    /// <summary>
    /// Puts one event in one queue, and completes only once the broker has confirmed that the queue holds it. It never
    /// creates the queue. To put the event in several queues, call it once for each.
    /// </summary>
    /// <exception cref="MessageNotConfirmedException">
    /// The queue does not exist, refused the event, or did not confirm it in time, or the broker could not be reached. The
    /// queue may still hold the event, so publishing it again can deliver it twice.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. The queue may hold the event.</exception>
    /// <exception cref="ArgumentException">
    /// The queue's name is blank, or the event is not one a consumer can read, such as one without an id.
    /// </exception>
    Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken);
}
