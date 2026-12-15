using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

// Legacy expansion assigned a prefix. Unnumbered history occupies the remaining free
// ordinals in (creation time, ID) order, skipping every number reserved by publication.
internal sealed class DefinitionOrdinals(AppDbContext db, DefinitionOrdinals.Owner owner)
{
    /// <summary>The form whose definitions are numbered, and its live pointer.</summary>
    internal sealed record Owner(long FormId, long TenantId, long? ActiveDefinitionId);

    /// <summary>The live definition's identity, stored number and creation time.</summary>
    internal sealed record Live(long Id, long? Number, DateTime CreatedAt);

    internal DefinitionOrdinals(AppDbContext db, Form form) : this(db, new Owner(form.Id, form.TenantId, form.ActiveDefinitionId))
    {
    }

    private IQueryable<FormDefinition> Rows => db.FormDefinitions.Where(d => !d.IsDeleted && d.FormId == owner.FormId && d.TenantId == owner.TenantId);
    private IQueryable<DefinitionNumberClaims.Claim> Claims => DefinitionNumberClaims.All(db)
        .Where(c => c.FormId == owner.FormId && c.TenantId == owner.TenantId);
    private IQueryable<Submission> Bindings => db.Submissions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
        .Where(s => s.FormId == owner.FormId && s.TenantId == owner.TenantId);
    private IQueryable<FormDefinition> Unnumbered => Rows.Where(d => d.Number == null && !Claims.Any(c => c.DefinitionId == d.Id) &&
        (!d.IsDraft || d.Id == owner.ActiveDefinitionId || Bindings.Any(s => s.FormDefinitionId == d.Id)));

    /// <summary>The live definition of a loaded form, if it belongs to the form.</summary>
    internal static Live? Of(Form form) =>
        form.ActiveDefinition is { } active && active.FormId == form.Id && active.TenantId == form.TenantId
            ? new Live(active.Id, active.Number, active.CreatedAt)
            : null;

    internal async Task<int?> ActiveAsync(Live? active, CancellationToken ct)
    {
        if (active is null || active.Number.HasValue)
        {
            return checked((int?)active?.Number);
        }
        var recorded = await Claims.Where(c => c.DefinitionId == active.Id).MinAsync(c => (long?)c.Number, ct);
        if (recorded.HasValue)
        {
            return checked((int?)recorded);
        }
        var index = await Unnumbered.CountAsync(d => d.CreatedAt < active.CreatedAt ||
            (d.CreatedAt == active.CreatedAt && d.Id <= active.Id), ct);
        return await ResolveAsync(index, ct);
    }

    private async Task<int> ResolveAsync(int index, CancellationToken ct)
    {
        var prefix = await DefinitionNumberClaims.VisibleLegacyPrefix(db).Where(d => d.TenantId == owner.TenantId && d.FormId == owner.FormId)
            .MaxAsync(d => d.Number, ct) ?? 0;
        var occupied = await Claims.Where(c => c.Number > prefix).Select(c => c.Number).Distinct().Order().ToListAsync(ct);
        var ordinal = prefix + index;
        foreach (var number in occupied)
        {
            if (number > ordinal)
            {
                break;
            }
            ordinal++;
        }
        return checked((int)ordinal);
    }
}
