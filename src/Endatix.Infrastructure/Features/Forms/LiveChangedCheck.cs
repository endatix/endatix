using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.Forms;

/// <summary>Warns when publishing the draft would replace a change that an older definition route made to the live form.</summary>
/// <remarks>Those routes do not touch the draft. The draft's history holds the live survey it started from, so the check
/// compares that with the live survey of today.</remarks>
internal sealed class LiveChangedCheck(AppDbContext db) : IFormDefinitionCheck
{
    public string Code => "draft/live-changed";
    public FormCheckStage Stage => FormCheckStage.Draft;

    public async Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        // Version zero is the live survey itself, and the commit refuses it once the live form moves.
        if (input.DraftVersion == 0)
        {
            return [];
        }
        var liveHash = await OlderRouteLiveHashAsync(input, cancellationToken);
        if (liveHash is null || liveHash == input.ContentHash || !await ChangedSinceDraftStartedAsync(input, liveHash, cancellationToken))
        {
            return [];
        }
        // The hash is part of what the author accepts: one more live change needs a new yes.
        return [new FormCheckFinding($"{Code}:", Code, "warning", false, true,
            "The live form was changed outside this draft, for example by a script. Publishing replaces that change.",
            new(), JsonSerializer.SerializeToElement(new { liveContentHash = liveHash }))];
    }

    // Null when nothing is live, or when the live version came from a publication and so from the draft.
    private async Task<string?> OlderRouteLiveHashAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        var form = await db.Forms.AsNoTracking().Include(form => form.ActiveDefinition)
            .SingleOrDefaultAsync(form => form.Id == input.FormId && form.TenantId == input.TenantId
                && form.ActiveDefinition!.PublishedFromDraftVersion == null, cancellationToken);
        return form is not null && LiveVersionNumber.LiveOf(form) is { } live && !LiveVersionNumber.IsNeverPublished(live)
            ? FormPublication.LiveContentHash(form)
            : null;
    }

    private async Task<bool> ChangedSinceDraftStartedAsync(FormCheckInput input, string liveHash, CancellationToken cancellationToken)
    {
        var start = await db.FormDraftOperations.AsNoTracking()
            .Where(row => row.FormId == input.FormId && row.TenantId == input.TenantId && row.Version <= input.DraftVersion
                && row.Kind == FormDraftOperationKinds.SNAPSHOT
                && DraftSnapshotReasons.FromLive.Contains(row.Reason))
            .OrderByDescending(row => row.Version)
            .Select(row => new { row.Version, row.ContentHash })
            .FirstOrDefaultAsync(cancellationToken);
        if (start is null)
        {
            return false;
        }
        // Once this draft was published, a live version from an older route is newer, even with the text the draft started from.
        return start.ContentHash != liveHash || await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .AnyAsync(version => version.FormId == input.FormId && version.TenantId == input.TenantId
                && version.PublishedFromDraftVersion >= start.Version, cancellationToken);
    }
}
