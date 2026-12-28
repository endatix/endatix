using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Creates queues. Their owner calls it before anything publishes to or receives from them.</summary>
[Experimental("ENDATIX0015")]
public interface IQueueSetup
{
    /// <summary>
    /// Makes sure the work queue exists with the settings a consumer accepts, and with a place for its dead letters, which
    /// the broker keeps with it. A second call with the same definition changes nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A queue of that name exists with other settings, another delivery limit included, the credentials may not create queues,
    /// the broker did not answer in time, or it cannot run the consumers safely. An existing queue is never changed to make it fit.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The broker cannot hold a queue of that name, such as one that is too long. Each transport documents its limits.
    /// </exception>
    Task EnsureAsync(QueueDefinition queue, CancellationToken cancellationToken);
}
