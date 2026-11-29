using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

internal static class DefinitionNumberClaims
{
    internal sealed record Claim(long TenantId, long FormId, long? DefinitionId, long Number);

    // Durable ownership outlives visibility. Project only keys and numbers; never
    // disable the filters on the enclosing query that returns forms or definitions.
    internal const string SQL = """
        SELECT "TenantId", "FormId", "Id" AS "DefinitionId", "Number" FROM "FormDefinitions"
        WHERE "Number" IS NOT NULL
        UNION ALL
        SELECT p."TenantId", p."FormId", d."Id" AS "DefinitionId", CAST(p."DefinitionNumber" AS bigint)
        FROM "FormPublications" p LEFT JOIN "FormDefinitions" d
          ON d."Id" = p."DefinitionId" AND d."FormId" = p."FormId" AND d."TenantId" = p."TenantId"
        WHERE p."DefinitionNumber" IS NOT NULL
        """;

    internal static IQueryable<Claim> All(AppDbContext db) => db.Database.SqlQueryRaw<Claim>(SQL);

    // Only visible backfilled rows set the prefix; a hidden higher claim reserves
    // its individual slot rather than moving every provisional number above it.
    internal static IQueryable<FormDefinition> VisibleLegacyPrefix(AppDbContext db) =>
        DefinitionOwnerFilter.Apply(db.FormDefinitions, db).Where(d => d.PublishedFromDraftVersion == null && d.Number != null);

    internal sealed record Status
    {
        public long FormId { get; init; }
        public bool Conflicted { get; init; }
    }

    internal static IQueryable<Status> ForVisibleForms(AppDbContext db)
    {
        // Identical receipts may repeat. A number with no owner cannot be allocated either.
        var claims = All(db);
        return from form in db.Forms
               // The globally unique form ID identifies the owner. A mismatched claim
               // signals reconciliation but never participates in numbering.
               let wrongTenant = claims.Any(c => c.FormId == form.Id && c.TenantId != form.TenantId)
               let duplicateNumber = claims.Where(c => c.FormId == form.Id && c.TenantId == form.TenantId)
                         .GroupBy(c => c.Number).Any((IGrouping<long, Claim> g) =>
                             g.Min<Claim, long?>(c => c.DefinitionId) != g.Max<Claim, long?>(c => c.DefinitionId)
                             || g.Count(c => c.DefinitionId != null) < g.Count())
               let duplicateId = claims.Where(c => c.FormId == form.Id && c.TenantId == form.TenantId)
                         .GroupBy(c => c.DefinitionId).Any((IGrouping<long?, Claim> g) =>
                             g.Min<Claim, long>(c => c.Number) != g.Max<Claim, long>(c => c.Number))
               select new Status { FormId = form.Id, Conflicted = wrongTenant || duplicateNumber || duplicateId };
    }

    internal static Task<bool> NeedsReconciliationAsync(AppDbContext db, Form form, CancellationToken ct) =>
        ForVisibleForms(db).Where(s => s.FormId == form.Id).Select(s => s.Conflicted).FirstOrDefaultAsync(ct);
}
