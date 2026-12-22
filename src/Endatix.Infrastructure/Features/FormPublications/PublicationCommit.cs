using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationCommit(AppDbContext db)
{
    internal async Task<CommitDecision> TryApplyAsync(FormPublication publication, CancellationToken ct)
    {
        if (!publication.HasCheckedWarningConsent())
        {
            return CommitDecision.ReviewRequired;
        }
        var (observed, current) = await ReadCommitInputsAsync(publication, ct);
        // A version-zero publication froze the live survey: a legacy edit since admission makes it stale, never overwritten.
        if (!Matches(observed, current) || !publication.MatchesAdmittedLive(current))
        {
            return CommitDecision.Changed;
        }
        await ApplyNumberAsync(current, publication, ct);
        return CommitDecision.Applied;
    }

    private async Task<(Form Observed, Form Current)> ReadCommitInputsAsync(FormPublication publication, CancellationToken ct)
    {
        var query = db.Forms.Include(f => f.ActiveDefinition)
            .Where(f => f.Id == publication.FormId && f.TenantId == publication.TenantId);
        var observed = await query.AsNoTracking().SingleAsync(ct);
        // By-ID edits need not touch Forms. Lock the actual rows before comparing and
        // assigning a number, including unnumbered legacy rows whose eligibility can change.
        await LockCommitInputsAsync(publication, ct);
        return (observed, await query.SingleAsync(ct));
    }

    private async Task ApplyNumberAsync(Form current, FormPublication publication, CancellationToken ct)
    {
        // Unchanged only against a published version: a legacy live row with the same content still gets an
        // insert-only version, so the publication always names a row that legacy routes cannot rewrite.
        var unchanged = current.ActiveDefinition?.IsPublishedVersion == true &&
            FormPublication.LiveContentHash(current) == publication.ContentHash;
        var ordinals = new DefinitionOrdinals(db, current);
        // Before the live pointer moves and before the new version takes its number.
        await ordinals.StoreAsync(ct);
        var number = unchanged ? (await ordinals.ActiveAsync(DefinitionOrdinals.Of(current), ct))!.Value : await ordinals.NextAsync(ct);
        Apply(current, publication, (number, unchanged));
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
                JOIN (SELECT Id FROM FormDefinitions WITH (FORCESEEK, INDEX(IX_FormDefinitions_FormId))
                      WHERE FormId={id} AND TenantId={tenant} AND Number IS NULL
                      UNION SELECT ActiveDefinitionId FROM Forms WHERE Id={id} AND TenantId={tenant}) targets
                    ON targets.Id=d.Id WHERE d.FormId={id} AND d.TenantId={tenant};
                """, ct)
            : db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "Forms" WHERE "Id"={id} AND "TenantId"={tenant} FOR UPDATE;
                SELECT d."Id" FROM "FormDefinitions" d WHERE d."FormId"={id} AND d."TenantId"={tenant}
                AND (d."Number" IS NULL OR d."Id"=(SELECT "ActiveDefinitionId" FROM "Forms" WHERE "Id"={id}))
                ORDER BY d."Id" FOR UPDATE OF d;
                """, ct);
    }
}

internal enum CommitDecision { Skipped, Applied, Changed, FailurePending, ReviewRequired }
