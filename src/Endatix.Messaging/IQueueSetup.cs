using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Creates queues. Their owner calls it before anything publishes to or receives from them.</summary>
[Experimental("ENDATIX0015")]
public interface IQueueSetup
{
    /// <summary>
    /// Makes sure the work queue and its dead letters, the queue <c>{name}.dlq</c>, exist with the settings a consumer
    /// accepts. A second call with the same definition changes nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A queue of that name exists with other settings, another delivery limit included, the user may not create queues,
    /// the broker did not answer in time, or it cannot run the consumers safely. An existing queue is never changed to make it fit.
    /// </exception>
    /// <exception cref="ArgumentException">The broker cannot hold a queue of that name, such as one that is too long.</exception>
    Task EnsureAsync(QueueDefinition queue, CancellationToken cancellationToken);
}
