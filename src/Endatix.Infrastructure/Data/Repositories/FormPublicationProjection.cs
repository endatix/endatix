using Endatix.Core.Entities;
using Endatix.Core.UseCases.Forms;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Adds each form's live number and draft state to a <see cref="FormDto"/> page in the same query.</summary>
internal static class FormPublicationProjection
{
    internal static IQueryable<FormDto> WithPublicationStatus(IQueryable<FormDto> forms, AppDbContext db)
    {
        var numbers = LiveVersionNumber.StoredNumbers(db);
        var definitions = DefinitionOwnerFilter.Apply(db.FormDefinitions, db);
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
               let number = live == null ? (long?)null : live.Number ?? LiveVersionNumber.Next(highest)
               select MarkFirstPublish(
                   Complete(form, number, FormDraft.HasUnpublishedChanges(draftHash, liveHash, legacy)),
                   (bool?)live!.IsDraft, EF.Property<string?>(live, "Source"));
    }

    private static FormDto Complete(FormDto form, long? number, bool pending) => form with
    {
        ActiveNumber = checked((int?)number),
        HasUnpublishedChanges = pending
    };

    /// <summary>Both values are null when nothing is live.</summary>
    private static FormDto MarkFirstPublish(FormDto form, bool? isDraft, string? source) => form with
    {
        AwaitsFirstPublish = FormDefinition.AwaitsFirstPublish(isDraft ?? false, source)
    };
}
