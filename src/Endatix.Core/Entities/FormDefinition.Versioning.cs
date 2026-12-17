using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

// Infrastructure maps them by name. Nothing writes them until the publish workflow lands; every row is legacy.
public partial class FormDefinition
{
    /// <summary>Published sequence number. Null for a legacy or unpublished row.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public long? Number { get; internal init; }

    /// <summary>The draft's Version frozen at publication. Null for a legacy row.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public long? PublishedFromDraftVersion { get; internal init; }

    /// <summary>The user who published this version, when known.</summary>
    internal long? CreatedBy { get; init; }

    /// <summary>How the version was made; see <see cref="ContentVersionSources"/>. Null on rows written before publish; read it as <see cref="ContentVersionSources.PUBLISH"/>.</summary>
    internal string? Source { get; init; }

    /// <summary>The number this version restored, when it is a restore.</summary>
    internal long? RestoredFromNumber { get; init; }

    /// <summary>Canonical hash of the published survey. Null for a legacy row: hash its <see cref="JsonData"/> instead,
    /// since old hosts can still edit legacy JSON.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public string? ContentHash { get; internal init; }

    /// <summary>The exact published survey text, kept beside the native JSON column. Null for a legacy row.</summary>
    internal string? PublishedJson { get; init; }
}
