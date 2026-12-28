using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Counts the dead letters of one queue and sends them back.</summary>
/// <remarks>
/// Both methods take the name of the work queue. The broker keeps its dead letters with it, where
/// <see cref="IQueueSetup.EnsureAsync"/> made room for them.
/// </remarks>
[Experimental("ENDATIX0015")]
public interface IDeadLetterAdmin
{
    /// <summary>Returns the number of dead letters waiting to be sent back.</summary>
    Task<int> CountAsync(string queue, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the queue's dead letters to that queue only, unchanged and with a delivery count of zero. A dead letter is
    /// removed only after the queue has accepted it. Returns the number sent back.
    /// </summary>
    Task<int> RedriveAsync(string queue, CancellationToken cancellationToken);
}
