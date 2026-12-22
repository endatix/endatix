using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

// A stored number wins. A form with no stored numbers keeps its legacy positions: the live definition's number is its
// position among the eligible rows in (creation time, ID) order. Once a version holds a number, an unnumbered row
// counts on from the last stored number before it, so a legacy row saved after a published version never shows a number
// that version holds, even when the rows counted before it stopped being eligible.
internal sealed class DefinitionOrdinals(AppDbContext db, DefinitionOrdinals.Owner owner)
{
    /// <summary>The form whose definitions are numbered, and its live pointer.</summary>
    internal sealed record Owner(long FormId, long TenantId, long? ActiveDefinitionId);

    /// <summary>The live definition's identity, stored number and creation time.</summary>
    internal sealed record Live(long Id, long? Number, DateTime CreatedAt);

    private sealed record Anchor(long Number, DateTime CreatedAt, long Id);

    internal DefinitionOrdinals(AppDbContext db, Form form) : this(db, new Owner(form.Id, form.TenantId, form.ActiveDefinitionId))
    {
    }

    private IQueryable<FormDefinition> AllRows => db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
        .Where(d => d.FormId == owner.FormId && d.TenantId == owner.TenantId);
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
        var upTo = Positioned.Where(d => d.CreatedAt < active.CreatedAt || (d.CreatedAt == active.CreatedAt && d.Id <= active.Id));
        var anchor = await LastStoredAsync(AllRows.Where(d => d.CreatedAt < active.CreatedAt ||
            (d.CreatedAt == active.CreatedAt && d.Id < active.Id)), ct);
        var shown = await CountOnAsync(upTo, anchor, ct);
        // A publication may have numbered the form between these reads, which miscounts. Its stored number is then the answer.
        var stored = await AllRows.Where(d => d.Id == active.Id).Select(d => d.Number).SingleOrDefaultAsync(ct);
        return checked((int)(stored ?? shown));
    }

    /// <summary>The number a newly published version takes: past every stored number, soft-deleted versions included
    /// (the unique index covers them), and past every position counted on from the last of them.</summary>
    internal async Task<long> NextAsync(CancellationToken ct) =>
        await CountOnAsync(Positioned, await LastStoredAsync(AllRows, ct), ct) + 1;

    /// <summary>Stores, on every version that has a position but no number, the number it shows. Call it under the form's lock,
    /// while the live pointer still names the version that shows a number: a replaced live draft loses its position.</summary>
    internal async Task StoreAsync(CancellationToken ct)
    {
        var unnumbered = await VersionsAsync(Positioned.Where(d => d.Number == null), ct);
        if (unnumbered.Count > 0)
        {
            var numbered = await VersionsAsync(AllRows.Where(d => d.Number != null), ct);
            await DefinitionNumbering.StoreAsync(db, DefinitionNumbering.Assign([.. numbered, .. unnumbered]), ct);
        }
    }

    private static Task<List<DefinitionNumbering.Version>> VersionsAsync(IQueryable<FormDefinition> rows, CancellationToken ct) =>
        rows.Select(d => new DefinitionNumbering.Version(d.Id, d.CreatedAt, d.Number)).ToListAsync(ct);

    private static Task<Anchor?> LastStoredAsync(IQueryable<FormDefinition> rows, CancellationToken ct) =>
        rows.Where(d => d.Number != null).OrderByDescending(d => d.Number)
            .Select(d => new Anchor(d.Number!.Value, d.CreatedAt, d.Id)).FirstOrDefaultAsync(ct);

    private static async Task<long> CountOnAsync(IQueryable<FormDefinition> positioned, Anchor? anchor, CancellationToken ct) =>
        anchor is null
            ? await positioned.CountAsync(ct)
            : anchor.Number + await positioned.CountAsync(d => d.Number == null &&
                (d.CreatedAt > anchor.CreatedAt || (d.CreatedAt == anchor.CreatedAt && d.Id > anchor.Id)), ct);
}
