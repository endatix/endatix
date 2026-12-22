using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>
/// The message cannot be read, and delivering it again would not help. The consumer gives the message up and
/// logs the exception's message as the reason.
/// </summary>
[Experimental("ENDATIX0012")]
public sealed class InvalidMessageException(string reason, Exception? innerException = null)
    : Exception(reason, innerException);
