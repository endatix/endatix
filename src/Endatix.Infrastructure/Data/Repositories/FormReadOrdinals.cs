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

    internal static IQueryable<Ordinal> UnnumberedActive(AppDbContext db)
    {
        var claims = DefinitionNumberClaims.All(db);
        var backfilled = DefinitionNumberClaims.VisibleLegacyPrefix(db);
        var history = EligibleLegacyRows(db, claims);
        var reserved = Reservations(db);
        return from live in DefinitionOwnerFilter.Apply(db.FormDefinitions, db).Where(d => d.Number == null)
               join f in db.Forms on new { DefinitionId = (long?)live.Id, live.FormId, live.TenantId }
                   equals new { DefinitionId = f.ActiveDefinitionId, FormId = f.Id, f.TenantId }
               let prefix = backfilled.Where(d => d.FormId == f.Id).Max(d => d.Number) ?? 0
               let index = history.Where(d => d.FormId == f.Id && d.TenantId == f.TenantId)
                   .Count(d => d.CreatedAt < live.CreatedAt || (d.CreatedAt == live.CreatedAt && d.Id <= live.Id))
               let skipped = reserved.Count(o => o.FormId == f.Id && o.TenantId == f.TenantId && o.FreeBefore < index)
               select new Ordinal
               {
                   FormId = f.Id,
                   Number = claims.Where(c => c.FormId == f.Id && c.TenantId == f.TenantId && c.DefinitionId == live.Id).Min(c => (int?)c.Number)
                       ?? (int)(prefix + index + skipped)
               };
    }

    private sealed record Binding(long TenantId, long FormId, long FormDefinitionId);

    private static IQueryable<FormDefinition> EligibleLegacyRows(AppDbContext db, IQueryable<DefinitionNumberClaims.Claim> claims)
    {
        // Deleted submissions also reserve their binding. IgnoreQueryFilters here would
        // disable the soft-delete filter on the outer forms page and submission count.
        var bindings = db.Database.SqlQuery<Binding>($"""SELECT "TenantId", "FormId", "FormDefinitionId" FROM "Submissions" """);
        return db.FormDefinitions.Where(d => d.Number == null && !claims.Any(c => c.TenantId == d.TenantId && c.FormId == d.FormId && c.DefinitionId == d.Id) &&
            (!d.IsDraft || db.Forms.Any(f => f.Id == d.FormId && f.ActiveDefinitionId == d.Id) ||
            bindings.Any(s => s.TenantId == d.TenantId && s.FormId == d.FormId && s.FormDefinitionId == d.Id)));
    }

    private sealed record Reservation(long TenantId, long FormId, long FreeBefore);

    // Rank the distinct reservations once, above the backfilled prefix. Number minus
    // prefix minus rank is the count of free slots before that reserved number.
    private static IQueryable<Reservation> Reservations(AppDbContext db)
    {
        var lateral = db.Database.IsSqlServer() ? "CROSS APPLY" : "CROSS JOIN LATERAL";
        var sql = $$"""
            SELECT f."TenantId", f."Id" AS "FormId", r."FreeBefore" FROM "Forms" f
            {{lateral}} (
                SELECT COALESCE(MAX(d."Number"), 0) AS "Prefix" FROM "FormDefinitions" d
                WHERE d."FormId" = f."Id" AND d."TenantId" = f."TenantId" AND d."IsDeleted" = {0}
                  AND d."PublishedFromDraftVersion" IS NULL
            ) p
            {{lateral}} (
                SELECT slots."Number" - p."Prefix" - ROW_NUMBER() OVER (ORDER BY slots."Number") AS "FreeBefore"
                FROM (SELECT DISTINCT c."Number" FROM ({{DefinitionNumberClaims.SQL}}) c
                      WHERE c."FormId" = f."Id" AND c."TenantId" = f."TenantId" AND c."Number" > p."Prefix") slots
            ) r
            """;
        return db.Database.SqlQueryRaw<Reservation>(sql, false);
    }
}
