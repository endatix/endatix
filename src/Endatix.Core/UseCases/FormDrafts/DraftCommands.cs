using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>The editable survey, its current precondition, and how it relates to the live form.
/// RecordsSinceSnapshot is the number of journal emissions after the last draft snapshot through Version;
/// it is zero before the first write and immediately after a draft snapshot.</summary>
public sealed record DraftResponse(long Version, string JsonData, string ContentHash, int? ActiveNumber,
    bool HasUnpublishedChanges, DateTime? LastModifiedAt, Actor? LastModifiedBy, int RecordsSinceSnapshot)
{
    /// <summary>Opaque proof of the projected document and its live pointer; absent on a persisted head.</summary>
    public string? BaselineToken { get; init; }

    /// <summary>Opaque observation of the live definition, for a discard's If-Live-Target; absent when nothing is live.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LiveTargetToken { get; init; }

    /// <summary>Project stored or initial state with explicitly UTC modification time on both providers.</summary>
    /// <param name="head">The persisted head, or the version-zero projection of <paramref name="live"/>.</param>
    /// <param name="live">The live pointer, its ordinal and its survey (the default survey when there is no pointer).</param>
    /// <param name="history">Who wrote the current version and the journal records since the last draft snapshot.</param>
    public static DraftResponse From(FormDraft head, DraftLive live, DraftHistory history) =>
        new(head.Version, head.JsonData, head.ContentHash, live.Number,
            head.Version != 0 && FormDraft.HasUnpublishedChanges(head.ContentHash, null, live.Json),
            head.ModifiedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, history.LastModifiedBy, history.RecordsSinceSnapshot)
        { BaselineToken = head.BaselineFor(live.ActiveDefinitionId) };
}

/// <summary>The live side of a draft read: the pointer, its ordinal, and the survey a version-zero draft projects.</summary>
[Experimental("ENDATIX0010")]
public sealed record DraftLive(long? ActiveDefinitionId, int? Number, string Json);

/// <summary>The writer of the current version, and the journal records since the latest draft snapshot.</summary>
[Experimental("ENDATIX0010")]
public sealed record DraftHistory(Actor? LastModifiedBy, int RecordsSinceSnapshot)
{
    /// <summary>A draft with no persisted head.</summary>
    public static DraftHistory None { get; } = new(null, 0);
}

/// <summary>An accepted autosave: the new version and server hash, without reading the live survey.</summary>
public sealed record DraftAppended(long Version, string ContentHash, int RecordsSinceSnapshot);

/// <summary>Read the draft or the unsaved projection of the active survey.</summary>
[Experimental("ENDATIX0010")]
public sealed record ReadDraft(long FormId) : IQuery<Result<DraftResponse>>;

/// <summary>A conditional edit to a form's draft.</summary>
[Experimental("ENDATIX0010")]
public abstract record WriteDraft(long FormId, long ExpectedVersion)
{
    /// <summary>Required observation for a version-zero write.</summary>
    public string? BaselineToken { get; init; }
}

/// <summary>Replace the whole survey with one draft snapshot.</summary>
[Experimental("ENDATIX0010")]
public sealed record ReplaceDraft(long FormId, long ExpectedVersion, string JsonData)
    : WriteDraft(FormId, ExpectedVersion), ICommand<Result<DraftResponse>>;

/// <summary>Append a batch of journal records and advance the draft head.</summary>
[Experimental("ENDATIX0010")]
public sealed record AppendDraft(long FormId, long ExpectedVersion, DraftJournalBatch Batch)
    : WriteDraft(FormId, ExpectedVersion), ICommand<Result<DraftAppended>>;

/// <summary>Append a draft snapshot of the active survey without removing the edit history.</summary>
[Experimental("ENDATIX0010")]
public sealed record DiscardDraft(long FormId, long ExpectedVersion)
    : WriteDraft(FormId, ExpectedVersion), ICommand<Result<DraftResponse>>
{
    /// <summary>Opaque observation of the live definition selected for discard.</summary>
    public string? LiveTargetToken { get; init; }
}

/// <summary>Stable codes for the draft failures a caller can act on. Each 503 carries one; so do per-form data states.</summary>
[Experimental("ENDATIX0010")]
public static class DraftErrorCodes
{
    /// <summary>Another writer holds the form's live target; retry after a short wait.</summary>
    public const string BUSY = "draft_busy";
    /// <summary>The commit's outcome is unknown; reload the draft before retrying.</summary>
    public const string WRITE_UNCONFIRMED = "draft_write_unconfirmed";
    /// <summary>The database rolled the write back to resolve contention; reload before retrying.</summary>
    public const string WRITE_ROLLED_BACK = "draft_write_rolled_back";
    /// <summary>The form's published version numbers need an operator to reconcile them.</summary>
    public const string NUMBER_RECONCILIATION_REQUIRED = "number_reconciliation_required";
}

/// <summary>The author-written messages behind <see cref="DraftErrorCodes"/>.</summary>
[Experimental("ENDATIX0010")]
public static class DraftErrors
{
    /// <summary>Lock contention on the live target.</summary>
    public const string BUSY = "This form's draft is busy. Retry shortly.";
    /// <summary>The commit acknowledgement was lost.</summary>
    public const string WRITE_UNCONFIRMED = "The draft write could not be confirmed. Reload the draft before retrying.";
    /// <summary>A deadlock victim.</summary>
    public const string WRITE_ROLLED_BACK = "The draft write was rolled back due to contention. Reload before retrying.";
    /// <summary>Conflicting published version numbers.</summary>
    public const string NUMBER_RECONCILIATION_REQUIRED = "This form's published version numbers require reconciliation.";

    /// <summary>The error code for an author-written draft message, or null for any other message.</summary>
    public static string? CodeFor(IEnumerable<string> errors) => errors.FirstOrDefault() switch
    {
        BUSY => DraftErrorCodes.BUSY,
        WRITE_UNCONFIRMED => DraftErrorCodes.WRITE_UNCONFIRMED,
        WRITE_ROLLED_BACK => DraftErrorCodes.WRITE_ROLLED_BACK,
        _ => null
    };

    /// <summary>A 409 that names the form whose published version numbers need reconciliation.</summary>
    public static Result<T> NumberReconciliation<T>(long formId) => Result<T>.Conflict(
        new ExistingResource(DraftErrorCodes.NUMBER_RECONCILIATION_REQUIRED, "formId",
            formId.ToString(System.Globalization.CultureInfo.InvariantCulture)), NUMBER_RECONCILIATION_REQUIRED);
}

/// <summary>Shape checks for the opaque tokens the draft routes accept in headers.</summary>
public static class DraftTokens
{
    /// <summary>Whether <paramref name="token"/> has the shape the server issues: 64 lowercase hex digits.</summary>
    public static bool IsWellFormed(string? token) => CanonicalContentHash.IsWellFormed(token);
}
