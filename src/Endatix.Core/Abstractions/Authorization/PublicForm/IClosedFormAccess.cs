using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Authorization.Access;

namespace Endatix.Core.Abstractions.Authorization.PublicForm;

/// <summary>Tells a visitor whom the form's access check refused whether the form is closed, or not there for them.</summary>
[Experimental("ENDATIX0009")]
public interface IClosedFormAccess
{
    /// <summary>
    /// Whether the form was published, is closed, and could be opened by this caller if it were open. False in every
    /// other case, so a caller who may not open the form cannot learn that it exists.
    /// </summary>
    Task<bool> IsClosedForCallerAsync(PublicFormAccessContext context, CancellationToken cancellationToken);
}
