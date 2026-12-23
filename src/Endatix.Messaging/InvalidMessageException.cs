using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>
/// The message cannot be read, and delivering it again would not help. The consumer gives the message up and
/// logs the exception's message as the reason, so it must hold no personal data. The inner exception can quote the body.
/// </summary>
[Experimental("ENDATIX0015")]
public sealed class InvalidMessageException(string reason, Exception? innerException = null)
    : Exception(reason, innerException);
