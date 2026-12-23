using System.Diagnostics.CodeAnalysis;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Versioning;

namespace Endatix.Core.Specifications;

/// <summary>
/// The versions that are untouched sample data. A form is sample data while its live version is one of them. Samples
/// seeded before the mark existed are not found.
/// </summary>
[Experimental("ENDATIX0009")]
public sealed class SampleVersionSpec : Specification<FormDefinition>
{
    /// <summary>Selects the versions by their mark alone; the caller picks the live one.</summary>
    public SampleVersionSpec() => Query.Where(definition => definition.Source == ContentVersionSources.SAMPLE);
}
