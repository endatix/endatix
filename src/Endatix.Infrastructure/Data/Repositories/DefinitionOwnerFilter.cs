using Ardalis.Specification;
using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Require definitions to match their form's tenant in reads, including count and paging.</summary>
internal sealed class DefinitionOwnerFilter(AppDbContext db) : IEvaluator
{
    public bool IsCriteriaEvaluator => true;

    public IQueryable<T> GetQuery<T>(IQueryable<T> query, ISpecification<T> specification) where T : class =>
        query is IQueryable<FormDefinition> definitions ? (IQueryable<T>)Apply(definitions, db) : query;

    private sealed record Owner(long Id, long TenantId);

    internal static IQueryable<FormDefinition> Apply(IQueryable<FormDefinition> definitions, AppDbContext db)
    {
        // An ordinary Forms query can hide the physical parent on the other side
        // of the mismatch. The unfiltered input contains ownership keys only.
        var owners = db.Database.SqlQuery<Owner>($"""SELECT "Id", "TenantId" FROM "Forms" """);
        return definitions.Where(d => !owners.Any(f => f.Id == d.FormId && f.TenantId != d.TenantId));
    }
}
