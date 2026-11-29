using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Exceptions;

/// <summary>An existing form advanced since an ordinary writer read it. Its write was not committed.</summary>
[Experimental("ENDATIX0009")]
public sealed class FormRevisionConflictException(long formId, Exception cause)
    : Exception("Form revision advanced.", cause)
{
    internal Result<T> Conflict<T>() => Result<T>.Conflict(
        new ExistingResource("form_revision_conflict", "formId", formId.ToString(CultureInfo.InvariantCulture)),
        "The form changed since it was read. Reload it before retrying your changes.");

    internal static async Task<Result<T>> MapAsync<T>(Task<Result<T>> operation)
    {
        try
        {
            return await operation;
        }
        catch (FormRevisionConflictException conflict)
        {
            return conflict.Conflict<T>();
        }
    }
}
