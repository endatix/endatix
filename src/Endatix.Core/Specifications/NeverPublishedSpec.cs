using System.Diagnostics.CodeAnalysis;
using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>
/// The versions whose form was never published, when that version is the live one. The one public way to the
/// rule, which the database runs.
/// </summary>
[Experimental("ENDATIX0009")]
public sealed class NeverPublishedSpec : Specification<FormDefinition>
{
    /// <summary>Selects the versions by the rule alone; the caller picks the live one.</summary>
    public NeverPublishedSpec() => Query.Where(FormDefinition.IsNeverPublished);
}
