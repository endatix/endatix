using System.Linq.Expressions;
using Ardalis.GuardClauses;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

/// <summary>A checked draft frozen by a publication, and the number its version takes.</summary>
internal sealed record PublishedDraft(long Number, long Version, string Json, string Hash);

// Infrastructure maps them by name. Only the publication commit writes them. A legacy row has none of them, except
// the Number it gets when a publication replaces it as the live version.
public partial class FormDefinition
{
    /// <summary>The version's number in its form, never changed or used again. Null for every legacy row, except one that was live
    /// when the form was published: that one stays editable, and <see cref="IsPublishedVersion"/> tells a published version.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public long? Number { get; internal init; }

    /// <summary>The draft's Version frozen at publication. Null for a legacy row.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public long? PublishedFromDraftVersion { get; internal init; }

    /// <summary>The user who published this version, when known.</summary>
    internal long? CreatedBy { get; init; }

    /// <summary>How the version was made; see <see cref="ContentVersionSources"/>. Null on every other row; read it as <see cref="ContentVersionSources.PUBLISH"/>.</summary>
    internal string? Source { get; private set; }

    /// <summary>The number this version restored, when it is a restore.</summary>
    internal long? RestoredFromNumber { get; init; }

    /// <summary>Canonical hash of the published survey. Null for a legacy row: hash its <see cref="JsonData"/> instead,
    /// since old hosts can still edit legacy JSON.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public string? ContentHash { get; internal init; }

    /// <summary>The exact published survey text, kept beside the native JSON column. Null for a legacy row.</summary>
    internal string? PublishedJson { get; init; }

    /// <summary>A version made by publication: insert-only, so its stored hash and number stay true.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public bool IsPublishedVersion => PublishedFromDraftVersion.HasValue;

    /// <summary>The refusal a legacy definition write returns for a <see cref="IsPublishedVersion"/> row.</summary>
    public const string PUBLISHED_VERSION_IS_READ_ONLY =
        "This version was published from the form's draft and cannot be changed. Save the draft and publish it instead.";

    /// <summary>
    /// The rule for a form that was never published, on its live version. A form from before the mark has no
    /// source, so it counts as published even when its version is flagged as a draft.
    /// </summary>
    internal static Expression<Func<FormDefinition, bool>> IsNeverPublished =>
        definition => definition.IsDraft && definition.Source == ContentVersionSources.CREATE;

    private static readonly Func<FormDefinition, bool> _isNeverPublished = IsNeverPublished.Compile();

    /// <summary>
    /// The <see cref="IsNeverPublished"/> rule for a loaded live version. It says nothing about a version that is no
    /// longer live: one a new version replaced can keep its mark.
    /// </summary>
    internal bool HasNeverBeenPublished => _isNeverPublished(this);

    /// <summary>Called on a version as it goes live on a form that was never published.</summary>
    internal void MarkNeverPublishedIfDraft()
    {
        if (IsDraft)
        {
            Source ??= ContentVersionSources.CREATE;
        }
    }

    /// <summary>
    /// Called on a never-published live version that a published one replaces. A write that read the mark before is
    /// then refused, as <see cref="Source"/> is a concurrency token.
    /// </summary>
    internal void ClearNeverPublishedMark()
    {
        if (HasNeverBeenPublished)
        {
            Source = null;
        }
    }

    /// <summary>Whether a write in place publishes: it publishes a draft, or changes a version that is published.</summary>
    /// <param name="isPublished">Whether the version counts as published before the write.</param>
    /// <param name="isDraft">The draft flag the write sends, or null to keep the current one.</param>
    /// <param name="jsonData">The JSON the write sends, or null to keep the current one.</param>
    internal bool IsPublishedBy(bool isPublished, bool? isDraft, string? jsonData) =>
        isPublished
            ? (jsonData ?? JsonData) != JsonData || (isDraft ?? IsDraft) != IsDraft
            : isDraft is false;

    /// <summary>The first version of a new form, which was never published. It is a draft, and the form's active version.</summary>
    internal static FormDefinition NeverPublished(long tenantId, string? jsonData) =>
        new(tenantId, isDraft: true, jsonData) { Source = ContentVersionSources.CREATE };

    /// <summary>The live version of a sample form. It is not a draft, and it is marked so that sample data can be left out.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0009")]
    public static FormDefinition CreateSample(long tenantId, string jsonData) =>
        new(tenantId, isDraft: false, jsonData) { Source = ContentVersionSources.SAMPLE };

    internal static FormDefinition FromDraft(Form form, PublishedDraft draft, ContentVersionStamp stamp)
    {
        Guard.Against.NegativeOrZero(form.Id);
        Guard.Against.NegativeOrZero(draft.Number);
        Guard.Against.Negative(draft.Version);
        return new FormDefinition(form.TenantId, isDraft: false, draft.Json)
        {
            FormId = form.Id,
            Number = draft.Number,
            PublishedFromDraftVersion = draft.Version,
            CreatedBy = stamp.By,
            CreatedAt = stamp.At,
            Source = ContentVersionSources.PUBLISH,
            ContentHash = draft.Hash,
            PublishedJson = draft.Json
        };
    }

    private void EnsureEditable()
    {
        if (IsPublishedVersion)
        {
            throw new InvalidOperationException(PUBLISHED_VERSION_IS_READ_ONLY);
        }
    }
}
