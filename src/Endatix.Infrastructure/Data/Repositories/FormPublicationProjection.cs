using Ardalis.Specification.EntityFrameworkCore;
using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Adds each form's live number and draft state to a <see cref="FormDto"/> page in the same query, and empties the
/// number and the publish date of a form that was never published.</summary>
internal static class FormPublicationProjection
{
    internal static IQueryable<FormDto> WithPublicationStatus(IQueryable<FormDto> forms, AppDbContext db)
    {
        var numbers = LiveVersionNumber.StoredNumbers(db);
        var definitions = DefinitionOwnerFilter.Apply(db.FormDefinitions, db);
        var neverPublished = db.FormDefinitions.WithSpecification(new NeverPublishedSpec());
        // The daily snapshot of an idle draft moves its ModifiedAt without an edit. It always follows an edit.
        var edits = db.FormDraftOperations.Where(row => row.Reason != DraftSnapshotReasons.IDLE);
        return from form in forms
               join draft in db.FormDrafts on Convert.ToInt64(form.Id) equals draft.FormId into heads
               from head in heads.DefaultIfEmpty()
               join definition in definitions on new { Id = Convert.ToInt64(form.ActiveDefinitionId), FormId = Convert.ToInt64(form.Id) }
                   equals new { definition.Id, definition.FormId } into versions
               from live in versions.DefaultIfEmpty()
               let draftHash = head == null ? null : head.ContentHash
               let liveHash = live != null && live.PublishedFromDraftVersion != null ? live.ContentHash : null
               // A legacy live row has no stored hash: read its text only when a draft head needs comparing.
               let legacy = draftHash != null && live != null && liveHash == null ? live.JsonData : null
               let highest = numbers.Where(n => n.FormId == Convert.ToInt64(form.Id)).Max(n => (long?)n.Number)
               let editedAt = edits.Where(row => row.FormId == head.FormId && row.Version >= head.Version - 1).Max(row => (DateTime?)row.CreatedAt)
               let number = live == null ? (long?)null : live.Number ?? LiveVersionNumber.Next(highest)
               select WithPublication(
                   Edited(Complete(form, number, FormDraft.HasUnpublishedChanges(draftHash, liveHash, legacy)), editedAt), neverPublished.Any(version => version.Id == live.Id));
    }

    private static FormDto Edited(FormDto form, DateTime? editedAt) => form with { DraftModifiedAt = editedAt };

    private static FormDto Complete(FormDto form, long? number, bool pending) => form with
    {
        ActiveNumber = checked((int?)number),
        HasUnpublishedChanges = pending
    };

    private static FormDto WithPublication(FormDto form, bool isNeverPublished) =>
        isNeverPublished ? form with { ActiveNumber = null, PublishedAt = null, PublishedBy = null } : form;
}
