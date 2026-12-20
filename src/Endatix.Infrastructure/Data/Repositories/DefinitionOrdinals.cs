using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

// A stored number wins. Otherwise the live definition's number is its position among the form's numbered versions and
// eligible legacy rows in (creation time, ID) order, so a legacy row saved after a published version never shows a
// number that version holds. A form with no stored numbers keeps its legacy positions.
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
    private IQueryable<Submission> Bindings => db.Submissions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
        .Where(s => s.FormId == owner.FormId && s.TenantId == owner.TenantId);
    private IQueryable<FormDefinition> Positioned => Rows.Where(d => d.Number != null || !d.IsDraft ||
        d.Id == owner.ActiveDefinitionId || Bindings.Any(s => s.FormDefinitionId == d.Id));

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
        return await Positioned.CountAsync(d => d.CreatedAt < active.CreatedAt ||
            (d.CreatedAt == active.CreatedAt && d.Id <= active.Id), ct);
    }

    /// <summary>The number a newly published version takes: past every stored number, soft-deleted versions included
    /// (the unique index covers them), and past every computed position.</summary>
    internal async Task<long> NextAsync(CancellationToken ct)
    {
        var stored = await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .Where(d => d.FormId == owner.FormId && d.TenantId == owner.TenantId)
            .MaxAsync(d => d.Number, ct) ?? 0;
        return Math.Max(stored, await Positioned.CountAsync(ct)) + 1;
    }
}
