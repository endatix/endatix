using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.Forms;

/// <summary>What a draft started from: the live survey it copied, and whether it was published after copying it.</summary>
internal sealed record DraftStart(string? ContentHash, bool PublishedSince);

/// <summary>Warns when publishing the draft would replace a change that an older definition route made to the live form.</summary>
/// <remarks>Those routes do not touch the draft. The draft's history holds the live survey it started from, so the check
/// compares that with the live survey of today. Those routes write at any time, so the live commit asks
/// <see cref="Warning"/> again under its row locks.</remarks>
internal sealed class LiveChangedCheck(AppDbContext db) : IFormDefinitionCheck
{
    private const string CODE = "draft/live-changed";

    public string Code => CODE;
    public FormCheckStage Stage => FormCheckStage.Draft;

    public async Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        var form = await db.Forms.AsNoTracking().Include(form => form.ActiveDefinition)
            .SingleOrDefaultAsync(form => form.Id == input.FormId && form.TenantId == input.TenantId, cancellationToken);
        if (form is null || UnseenLiveHash(form, input.ContentHash) is null)
        {
            return [];
        }
        var start = await ReadStartAsync(input, cancellationToken);
        return Warning(form, input.ContentHash, start) is { } warning ? [warning] : [];
    }

    /// <summary>Reads what the draft version started from. A form's draft history below a version never changes, and its
    /// published versions change only under its publication lock. Null when the draft has no start to compare with.</summary>
    internal async Task<DraftStart?> ReadStartAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        // Version zero is the live survey itself, and the commit refuses it once the live form moves.
        if (input.DraftVersion == 0)
        {
            return null;
        }
        var start = await db.FormDraftOperations.AsNoTracking()
            .Where(row => row.FormId == input.FormId && row.TenantId == input.TenantId && row.Version <= input.DraftVersion
                && row.Kind == FormDraftOperationKinds.SNAPSHOT
                && DraftSnapshotReasons.FromLive.Contains(row.Reason))
            .OrderByDescending(row => row.Version)
            .Select(row => new { row.Version, row.ContentHash })
            .FirstOrDefaultAsync(cancellationToken);
        if (start is null)
        {
            return null;
        }
        return new(start.ContentHash, await PublishedSinceAsync(input, start.Version, cancellationToken));
    }

    private Task<bool> PublishedSinceAsync(FormCheckInput input, long startVersion, CancellationToken cancellationToken) =>
        db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .AnyAsync(version => version.FormId == input.FormId && version.TenantId == input.TenantId
                && version.PublishedFromDraftVersion >= startVersion, cancellationToken);

    /// <summary>The warning for publishing the survey of <paramref name="draftHash"/> over the live form as loaded in
    /// <paramref name="form"/>, or null. It reads no database.</summary>
    internal static FormCheckFinding? Warning(Form form, string draftHash, DraftStart? start)
    {
        // Once this draft was published, a live version from an older route is newer, even with the text the draft started from.
        if (start is null || UnseenLiveHash(form, draftHash) is not { } liveHash
            || (start.ContentHash == liveHash && !start.PublishedSince))
        {
            return null;
        }
        // The hash is part of what the author accepts: one more live change needs a new yes.
        return new FormCheckFinding($"{CODE}:", CODE, "warning", false, true,
            "The live form was changed outside this draft, for example by a script. Publishing replaces that change.",
            new(), JsonSerializer.SerializeToElement(new { liveContentHash = liveHash }));
    }

    // The live survey's hash when it could hold a change the draft lacks. Null when nothing is live, when the live version
    // came from a publication and so from the draft, or when it equals the draft.
    private static string? UnseenLiveHash(Form form, string draftHash)
    {
        if (LiveVersionNumber.LiveOf(form) is not { PublishedFromDraftVersion: null } live || LiveVersionNumber.IsNeverPublished(live))
        {
            return null;
        }
        var liveHash = FormPublication.LiveContentHash(form);
        return liveHash == draftHash ? null : liveHash;
    }
}
