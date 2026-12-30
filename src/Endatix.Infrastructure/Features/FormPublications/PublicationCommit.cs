using System.Text;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.Infrastructure.Features.Forms;
using Endatix.Infrastructure.Features.Submissions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationCommit(AppDbContext db, LiveChangedCheck liveChanged,
    IOptions<SubmissionAccessTokenOptions> tokenOptions)
{
    internal async Task<CommitDecision> TryApplyAsync(FormPublication publication, CancellationToken ct)
    {
        if (!publication.HasCheckedWarningConsent())
        {
            return CommitDecision.ReviewRequired;
        }
        var start = await ReadDraftStartAsync(publication, ct);
        var (observed, current) = await ReadCommitInputsAsync(publication, ct);
        // A version-zero publication froze the live survey: a legacy edit since admission makes it stale, never overwritten.
        if (!Matches(observed, current) || !publication.MatchesAdmittedLive(current))
        {
            return CommitDecision.Changed;
        }
        if (RefusesLiveChange(publication, current, start))
        {
            return CommitDecision.Refused;
        }
        await ApplyNumberAsync(current, publication, ct);
        return CommitDecision.Applied;
    }

    // Read before the row locks: a legacy writer holds the version it is inserting while it waits for the form, so a read
    // of the form's versions under them could deadlock with it.
    private Task<DraftStart?> ReadDraftStartAsync(FormPublication publication, CancellationToken ct) =>
        liveChanged.ReadStartAsync(new(publication.TenantId, publication.FormId, publication.DraftVersion,
            publication.ContentHash, default), ct);

    // The legacy routes take no lock of ours, so one can change the live form after the checks passed. The row locks hold
    // it still now, so it is what the commit would replace.
    private bool RefusesLiveChange(FormPublication publication, Form current, DraftStart? start)
    {
        if (LiveChangedCheck.Warning(current, publication.ContentHash, start) is not { } warning || publication.HasAccepted(warning))
        {
            return false;
        }
        publication.RefuseForNewWarning(warning, Encoding.UTF8.GetBytes(tokenOptions.Value.AccessTokenSigningKey));
        return true;
    }

    private async Task<(Form Observed, Form Current)> ReadCommitInputsAsync(FormPublication publication, CancellationToken ct)
    {
        var query = db.Forms.Include(f => f.ActiveDefinition)
            .Where(f => f.Id == publication.FormId && f.TenantId == publication.TenantId);
        var observed = await query.AsNoTracking().SingleAsync(ct);
        // By-ID edits need not touch Forms. Lock the live row too before comparing and numbering it.
        await LockCommitInputsAsync(publication, ct);
        return (observed, await query.SingleAsync(ct));
    }

    private async Task ApplyNumberAsync(Form current, FormPublication publication, CancellationToken ct)
    {
        // Unchanged only against a published version: a legacy live row with the same content still gets an
        // insert-only version, so the publication always names a row that legacy routes cannot rewrite.
        var unchanged = current.ActiveDefinition?.IsPublishedVersion == true &&
            FormPublication.LiveContentHash(current) == publication.ContentHash;
        var live = LiveVersionNumber.LiveOf(current);
        var highest = await SettleLiveAsync(live, await LiveVersionNumber.HighestAsync(db, current.Id, ct), ct);
        Apply(current, publication, (unchanged ? (live!.Number ?? highest)!.Value : LiveVersionNumber.Next(highest), unchanged));
    }

    // A live version keeps the number it shows, so one without a number takes the next, and the new version the one
    // after. A never-published version shows none and only loses its mark. Returns the highest number in use.
    private async Task<long?> SettleLiveAsync(FormDefinition? live, long? highest, CancellationToken ct)
    {
        if (live is not null && LiveVersionNumber.IsNeverPublished(live))
        {
            await LiveVersionNumber.ClearNeverPublishedAsync(db, live.Id, ct);
            return highest;
        }

        if (live is null || live.Number is not null)
        {
            return highest;
        }

        var next = LiveVersionNumber.Next(highest);
        await LiveVersionNumber.StoreAsync(db, (live.Id, next), ct);
        return next;
    }

    private static bool Matches(Form observed, Form current) =>
        observed.Revision == current.Revision && observed.ActiveDefinitionId == current.ActiveDefinitionId &&
        FormPublication.LiveContentHash(observed) == FormPublication.LiveContentHash(current);

    private void Apply(Form current, FormPublication publication, (long Number, bool Unchanged) plan)
    {
        if (!plan.Unchanged)
        {
            var definition = publication.Publish(current, plan.Number);
            db.FormDefinitions.Add(definition);
            // The insert generator assigned the definition's id. Resolve the form's
            // pending navigation to that key before recording the live pointer.
            db.Entry(current).DetectChanges();
        }
        publication.RecordActiveCommit(current, plan.Number, plan.Unchanged);
    }

    // The SQL Server definition FK checks the parent key on insert. Protect new
    // definitions for this form without reserving a gap shared by other empty forms.
    private Task<int> LockCommitInputsAsync(FormPublication publication, CancellationToken ct)
    {
        var id = publication.FormId;
        var tenant = publication.TenantId;
        return db.Database.IsSqlServer()
            ? db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT Id FROM Forms WITH (XLOCK, FORCESEEK, INDEX(PK_Forms)) WHERE Id={id} AND TenantId={tenant};
                SELECT d.Id FROM FormDefinitions d WITH (UPDLOCK, FORCESEEK, INDEX(PK_FormDefinitions))
                JOIN Forms f ON f.ActiveDefinitionId=d.Id WHERE f.Id={id} AND f.TenantId={tenant} AND d.TenantId={tenant};
                """, ct)
            : db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "Forms" WHERE "Id"={id} AND "TenantId"={tenant} FOR UPDATE;
                SELECT d."Id" FROM "FormDefinitions" d JOIN "Forms" f ON f."ActiveDefinitionId"=d."Id"
                WHERE f."Id"={id} AND f."TenantId"={tenant} AND d."TenantId"={tenant} FOR UPDATE OF d;
                """, ct);
    }
}

internal enum CommitDecision { Skipped, Applied, Changed, FailurePending, ReviewRequired, Refused }
