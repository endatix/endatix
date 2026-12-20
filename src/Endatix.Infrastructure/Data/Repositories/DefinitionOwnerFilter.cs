using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Requires definitions to match their form's tenant in the publication reads.</summary>
internal static class DefinitionOwnerFilter
{
    private sealed record Owner(long Id, long TenantId);

    internal static IQueryable<FormDefinition> Apply(IQueryable<FormDefinition> definitions, AppDbContext db)
    {
        // An ordinary Forms query can hide the physical parent on the other side
        // of the mismatch. The unfiltered input contains ownership keys only.
        var owners = db.Database.SqlQuery<Owner>($"""SELECT "Id", "TenantId" FROM "Forms" """);
        return definitions.Where(d => !owners.Any(f => f.Id == d.FormId && f.TenantId != d.TenantId));
    }
}
