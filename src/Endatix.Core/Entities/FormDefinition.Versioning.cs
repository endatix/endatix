using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

// Internal to Core; Infrastructure maps them by name. The publish workflow that writes them comes later.
public partial class FormDefinition
{
    /// <summary>Published sequence number. Null for a legacy or unpublished row.</summary>
    internal long? Number { get; init; }

    /// <summary>The draft version frozen at publication. Null for a legacy row.</summary>
    internal long? PublishedFromDraftVersion { get; init; }

    /// <summary>The user who published this version, when known.</summary>
    internal long? CreatedBy { get; init; }

    /// <summary>How the version was made; see <see cref="ContentVersionSources"/>. Null on rows written before publish; read it as <see cref="ContentVersionSources.PUBLISH"/>.</summary>
    internal string? Source { get; init; }

    /// <summary>The number this version restored, when it is a restore.</summary>
    internal long? RestoredFromNumber { get; init; }

    /// <summary>Canonical hash of the published survey. Null for a legacy row.</summary>
    internal string? ContentHash { get; init; }

    /// <summary>The exact published survey text, kept beside the native JSON column. Null for a legacy row.</summary>
    internal string? PublishedJson { get; init; }
}
