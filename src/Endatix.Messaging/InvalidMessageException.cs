using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>
/// The message cannot be read, and delivering it again would not help. The exception's message is the reason
/// recorded for the dead letter.
/// </summary>
[Experimental("ENDATIX0012")]
public sealed class InvalidMessageException(string reason, Exception? innerException = null)
    : Exception(reason, innerException);
