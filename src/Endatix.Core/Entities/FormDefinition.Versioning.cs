using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

#pragma warning disable S1144, S4487, CS0169 // EF Core reads and sets these columns; the publish workflow that writes them comes later.
public partial class FormDefinition
{
    /// <summary>Published sequence number. Null for a legacy or unpublished row.</summary>
    public long? Number { get; private set; }

    /// <summary>The draft version frozen at publication. Null for a legacy row.</summary>
    public long? PublishedFromDraftVersion { get; private set; }

    /// <summary>The user who published this version, when known.</summary>
    public long? CreatedBy { get; private set; }

    /// <summary>How the version was made; see <see cref="ContentVersionSources"/>.</summary>
    public string Source { get; private set; } = ContentVersionSources.PUBLISH;

    /// <summary>The number this version restored, when it is a restore.</summary>
    public long? RestoredFromNumber { get; private set; }

    /// <summary>Canonical hash of the published survey. Null for a legacy row.</summary>
    public string? ContentHash { get; private set; }

    // The exact published survey text, kept beside the native JSON column. Null for a legacy row.
    private string? _publishedJson;
}
#pragma warning restore S1144, S4487, CS0169
