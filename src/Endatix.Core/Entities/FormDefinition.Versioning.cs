using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

// EF Core loads these columns. The publish workflow that writes them comes later.
public partial class FormDefinition
{
    /// <summary>Published sequence number. Null for a legacy or unpublished row.</summary>
    [Experimental("ENDATIX0009")]
    public long? Number { get; internal init; }

    /// <summary>The draft version frozen at publication. Null for a legacy row.</summary>
    [Experimental("ENDATIX0009")]
    public long? PublishedFromDraftVersion { get; internal init; }

    /// <summary>The user who published this version, when known.</summary>
    [Experimental("ENDATIX0009")]
    public long? CreatedBy { get; internal init; }

    /// <summary>How the version was made; see <see cref="ContentVersionSources"/>. Null on rows written before publish; read it as <see cref="ContentVersionSources.PUBLISH"/>.</summary>
    [Experimental("ENDATIX0009")]
    public string? Source { get; internal init; }

    /// <summary>The number this version restored, when it is a restore.</summary>
    [Experimental("ENDATIX0009")]
    public long? RestoredFromNumber { get; internal init; }

    /// <summary>Canonical hash of the published survey. Null for a legacy row.</summary>
    [Experimental("ENDATIX0009")]
    public string? ContentHash { get; internal init; }

    /// <summary>The exact published survey text, kept beside the native JSON column. Null for a legacy row.</summary>
    internal string? PublishedJson { get; init; }
}
