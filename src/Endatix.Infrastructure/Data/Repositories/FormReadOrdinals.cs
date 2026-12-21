using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

internal static class FormReadOrdinals
{
    internal sealed record Ordinal
    {
        public long FormId { get; init; }
        public int Number { get; init; }
    }

    // The live definition's number, as DefinitionOrdinals gives it: the last stored number before it (its anchor), plus its
    // position among the eligible legacy rows after that anchor (all of them when there is none), in (creation time, ID)
    // order. A legacy row saved after a published version never shows a number that version holds.
    internal static IQueryable<Ordinal> UnnumberedActive(AppDbContext db)
    {
        var history = EligibleLegacyRows(db);
        return from a in AnchoredLive(db)
               select new Ordinal
               {
                   FormId = a.FormId,
                   Number = (int)(a.AnchorNumber ?? 0) + history.Count(d => d.FormId == a.FormId && d.TenantId == a.TenantId &&
                       (d.CreatedAt < a.LiveCreatedAt || (d.CreatedAt == a.LiveCreatedAt && d.Id <= a.LiveId)) &&
                       (a.AnchorId == null || d.CreatedAt > a.AnchorCreatedAt || (d.CreatedAt == a.AnchorCreatedAt && d.Id > a.AnchorId)))
               };
    }

    private sealed record Anchored
    {
        public long FormId { get; init; }
        public long TenantId { get; init; }
        public long LiveId { get; init; }
        public DateTime LiveCreatedAt { get; init; }
        public long? AnchorNumber { get; init; }
        public long? AnchorId { get; init; }
        public DateTime? AnchorCreatedAt { get; init; }
    }

    // Each unnumbered live definition with the highest-numbered version saved before it, when there is one.
    private static IQueryable<Anchored> AnchoredLive(AppDbContext db)
    {
        var numbered = NumberedRows(db);
        return from live in DefinitionOwnerFilter.Apply(db.FormDefinitions, db).Where(d => d.Number == null)
               join f in db.Forms on new { DefinitionId = (long?)live.Id, live.FormId, live.TenantId }
                   equals new { DefinitionId = f.ActiveDefinitionId, FormId = f.Id, f.TenantId }
               let anchor = numbered.Where(n => n.FormId == f.Id && n.TenantId == f.TenantId &&
                       (n.CreatedAt < live.CreatedAt || (n.CreatedAt == live.CreatedAt && n.Id < live.Id)))
                   .OrderByDescending(n => n.Number).FirstOrDefault()
               select new Anchored
               {
                   FormId = f.Id,
                   TenantId = f.TenantId,
                   LiveId = live.Id,
                   LiveCreatedAt = live.CreatedAt,
                   AnchorNumber = anchor == null ? null : anchor.Number,
                   AnchorId = anchor == null ? null : anchor.Id,
                   AnchorCreatedAt = anchor == null ? null : anchor.CreatedAt
               };
    }

    private sealed record NumberedRow(long TenantId, long FormId, long Id, long Number, DateTime CreatedAt);

    // Soft-deleted versions keep their numbers (the unique index covers them). Raw SQL, as for the bindings below, so the
    // soft-delete filter stays on the outer forms page.
    private static IQueryable<NumberedRow> NumberedRows(AppDbContext db) => db.Database.SqlQuery<NumberedRow>(
        $"""SELECT "TenantId", "FormId", "Id", "Number", "CreatedAt" FROM "FormDefinitions" WHERE "Number" IS NOT NULL""");

    private sealed record Binding(long TenantId, long FormId, long FormDefinitionId);

    private static IQueryable<FormDefinition> EligibleLegacyRows(AppDbContext db)
    {
        // Deleted submissions also reserve their binding. IgnoreQueryFilters here would
        // disable the soft-delete filter on the outer forms page and submission count.
        var bindings = db.Database.SqlQuery<Binding>($"""SELECT "TenantId", "FormId", "FormDefinitionId" FROM "Submissions" """);
        return db.FormDefinitions.Where(d => d.Number == null &&
            (!d.IsDraft || db.Forms.Any(f => f.Id == d.FormId && f.ActiveDefinitionId == d.Id) ||
            bindings.Any(s => s.TenantId == d.TenantId && s.FormId == d.FormId && s.FormDefinitionId == d.Id)));
    }
}
