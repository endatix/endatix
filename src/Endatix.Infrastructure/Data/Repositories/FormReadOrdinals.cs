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

    // The live definition's position among its form's eligible legacy rows in (creation time, ID) order.
    internal static IQueryable<Ordinal> UnnumberedActive(AppDbContext db)
    {
        var history = EligibleLegacyRows(db);
        return from live in DefinitionOwnerFilter.Apply(db.FormDefinitions, db).Where(d => d.Number == null)
               join f in db.Forms on new { DefinitionId = (long?)live.Id, live.FormId, live.TenantId }
                   equals new { DefinitionId = f.ActiveDefinitionId, FormId = f.Id, f.TenantId }
               select new Ordinal
               {
                   FormId = f.Id,
                   Number = history.Where(d => d.FormId == f.Id && d.TenantId == f.TenantId)
                       .Count(d => d.CreatedAt < live.CreatedAt || (d.CreatedAt == live.CreatedAt && d.Id <= live.Id))
               };
    }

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
