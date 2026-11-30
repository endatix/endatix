using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

// Legacy expansion assigned a prefix. Unnumbered history occupies the remaining free
// ordinals in (creation time, ID) order, skipping every number reserved by publication.
internal sealed class DefinitionOrdinals(AppDbContext db, Form form)
{
    private IQueryable<FormDefinition> Rows => db.FormDefinitions.Where(d => !d.IsDeleted && d.FormId == form.Id && d.TenantId == form.TenantId);
    private IQueryable<DefinitionNumberClaims.Claim> Claims => DefinitionNumberClaims.All(db)
        .Where(c => c.FormId == form.Id && c.TenantId == form.TenantId);
    private IQueryable<Submission> Bindings => db.Submissions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
        .Where(s => s.FormId == form.Id && s.TenantId == form.TenantId);
    private IQueryable<FormDefinition> Unnumbered => Rows.Where(d => d.Number == null && !Claims.Any(c => c.DefinitionId == d.Id) &&
        (!d.IsDraft || d.Id == form.ActiveDefinitionId || Bindings.Any(s => s.FormDefinitionId == d.Id)));

    internal async Task<int?> ActiveAsync(CancellationToken ct)
    {
        if (form.ActiveDefinition is not { } active || active.Number.HasValue)
        {
            return checked((int?)form.ActiveDefinition?.Number);
        }
        var recorded = await Claims.Where(c => c.DefinitionId == active.Id).MinAsync(c => (long?)c.Number, ct);
        if (recorded.HasValue)
        {
            return checked((int?)recorded);
        }
        var index = await Unnumbered.CountAsync(d => d.CreatedAt < active.CreatedAt ||
            (d.CreatedAt == active.CreatedAt && d.Id <= active.Id), ct);
        return await ResolveAsync(index, next: false, ct);
    }

    internal async Task<int> NextAsync(CancellationToken ct) =>
        await ResolveAsync(await Unnumbered.CountAsync(ct), next: true, ct);

    private async Task<int> ResolveAsync(int index, bool next, CancellationToken ct)
    {
        var prefix = await DefinitionNumberClaims.VisibleLegacyPrefix(db).Where(d => d.TenantId == form.TenantId && d.FormId == form.Id)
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
        return checked((int)(next ? Math.Max(ordinal, occupied.LastOrDefault()) + 1 : ordinal));
    }
}
