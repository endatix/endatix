namespace Endatix.Core.Exceptions;

/// <summary>
/// A save of a form found its row changed after the form was read: another writer, such as a publication, saved it in
/// between. The whole save rolled back, its outbox rows with it; the caller reads the form again.
/// </summary>
public sealed class FormChangedException : Exception
{
    /// <summary>Creates the exception with its <paramref name="message"/> and the provider's conflict.</summary>
    public FormChangedException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
