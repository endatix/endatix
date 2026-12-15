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
}
