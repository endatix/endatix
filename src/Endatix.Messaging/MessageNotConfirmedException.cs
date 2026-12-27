using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>
/// The broker did not confirm that a queue holds an event. The message names the queue, the event's id and type, and why;
/// it holds nothing from the event's data, so it can be logged and stored.
/// </summary>
[Experimental("ENDATIX0015")]
public sealed class MessageNotConfirmedException(string reason, Exception? innerException = null)
    : Exception(reason, innerException);
