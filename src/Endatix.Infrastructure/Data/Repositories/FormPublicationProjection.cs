using Endatix.Core.Entities;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Adds each form's live number and draft state to a <see cref="FormDto"/> page in the same query.</summary>
internal static class FormPublicationProjection
{
    internal static IQueryable<FormDto> WithPublicationStatus(IQueryable<FormDto> forms, AppDbContext db)
    {
        var ordinals = FormReadOrdinals.UnnumberedActive(db);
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
               let number = (int?)live.Number ?? ordinals.Where(o => o.FormId == Convert.ToInt64(form.Id)).Select(o => (int?)o.Number).FirstOrDefault()
               select Complete(form, number, FormDraft.HasUnpublishedChanges(draftHash, liveHash, legacy));
    }

    private static FormDto Complete(FormDto form, int? number, bool pending) => form with
    {
        ActiveNumber = number,
        HasUnpublishedChanges = pending
    };
}
