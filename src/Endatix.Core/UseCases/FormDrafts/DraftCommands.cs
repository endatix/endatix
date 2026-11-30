using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>The editable survey, its current precondition, and how it relates to the live form.
/// RecordsSinceSnapshot is the number of journal emissions after the last snapshot through Version;
/// it is zero before the first write and immediately after a snapshot.</summary>
[Experimental("ENDATIX0007")]
public sealed record DraftResponse(long Version, string JsonData, string ContentHash, int? ActiveNumber,
    bool HasUnpublishedChanges, DateTime? LastModifiedAt, Actor? LastModifiedBy, int RecordsSinceSnapshot)
{
    /// <summary>The original saved or unchanged outcome, present only for a keyed write.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }
    /// <summary>Opaque proof of the projected document and its live pointer; absent on a persisted head.</summary>
    public string? BaselineToken { get; init; }

    /// <summary>Project stored or initial state with explicitly UTC modification time on both providers.</summary>
    public static DraftResponse From(FormDraft head, (Form Form, int? Number) live, (Actor? Actor, int SinceSnapshot) history)
    {
        var liveHash = live.Form.ActiveDefinition?.ContentHash ?? Versioning.CanonicalSurveyJson.PublishedHash(FormDefinitionDefaults.Json);
        return new(head.Version, head.JsonData, head.ContentHash, live.Number, head.ContentHash != liveHash,
            head.ModifiedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, history.Actor, history.SinceSnapshot)
        { BaselineToken = head.BaselineFor(live.Form.ActiveDefinitionId) };
    }
}

/// <summary>Read the draft or the unsaved projection of the active survey.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReadDraft(long FormId) : IQuery<Result<DraftResponse>>;

/// <summary>A conditional edit to a form's draft.</summary>
[Experimental("ENDATIX0007")]
public abstract record WriteDraft(long FormId, long ExpectedVersion) : ICommand<Result<DraftResponse>>
{
    /// <summary>Required observation for a version-zero write.</summary>
    public string? BaselineToken { get; init; }
}
/// <summary>Replace the whole survey with one snapshot.</summary>
[Experimental("ENDATIX0007")]
public sealed record ReplaceDraft(long FormId, long ExpectedVersion, string JsonData) : WriteDraft(FormId, ExpectedVersion);
/// <summary>Append a batch of journal records and advance the draft head.</summary>
[Experimental("ENDATIX0007")]
public sealed record AppendDraft(long FormId, long ExpectedVersion, DraftJournalBatch Batch) : WriteDraft(FormId, ExpectedVersion);
/// <summary>Append a snapshot of the active survey without removing the edit history.</summary>
[Experimental("ENDATIX0007")]
public sealed record DiscardDraft(long FormId, long ExpectedVersion) : WriteDraft(FormId, ExpectedVersion)
{
    /// <summary>Opaque observation of the live definition selected for discard.</summary>
    public string? LiveTargetToken { get; init; }
}
