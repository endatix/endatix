using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>Counts the dead letters of one queue and sends them back.</summary>
/// <remarks>
/// Both methods take the name of the work queue. Its dead letters are in the queue <c>{queue}.dlq</c>, which whoever
/// creates the work queue creates with it.
/// </remarks>
[Experimental("ENDATIX0012")]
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
