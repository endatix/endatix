using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record PublicationKey(long TenantId, long FormId, long Id);

internal sealed class PublicationRun(AppDbContext db, PublicationStages stages, PublicationLock formLock,
    PublicationCommit commit, PublicationFollowUp followUp)
{
    private Task<FormPublication?> FindAsync(PublicationKey key, CancellationToken ct) =>
        PublicationLock.Rows(db, key).SingleOrDefaultAsync(ct);

    internal async Task CheckAsync(PublicationKey key, CancellationToken ct)
    {
        var publication = await FindAsync(key, ct);
        if (publication?.Status == "queued")
        {
            publication.BeginCheck();
            await db.SaveChangesAsync(ct);
        }
        if (publication?.Status != "checking")
        {
            return;
        }
        await FinishCheckAsync(publication, ct);
    }

    private async Task FinishCheckAsync(FormPublication publication, CancellationToken ct)
    {
        var result = await stages.RunAsync(publication, PublicationPhase.BeforeCommit, ct);
        if (result.IsSuccess && result.Value is { } report)
        {
            publication.FinishCheck(report);
        }
        else
        {
            publication.Fail();
        }
        await db.SaveChangesAsync(ct);
    }

    internal async Task CommitAsync(PublicationKey key, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (await CommitOnceAsync(key, ct))
            {
                return;
            }
        }
        await FailStageAsync(key, "committing", ct);
    }

    private async Task<bool> CommitOnceAsync(PublicationKey key, CancellationToken ct)
    {
        var (advanced, unconfirmed) = await formLock.ExecuteAsync<PublicationRun, bool>(
            (key.TenantId, key.FormId), (writer, token) => writer.SaveCommitAsync(key, token), ct);
        if (!advanced)
        {
            return false;
        }
        if (!unconfirmed || await CanFollowUpAsync(key, ct))
        {
            await CompleteAsync(key, ct);
        }
        return true;
    }

    private async Task<bool> CanFollowUpAsync(PublicationKey key, CancellationToken ct)
    {
        if (await formLock.ObserveStatusAsync(key, ct) == "committing")
        {
            await FailStageAsync(key, "committing", ct);
            return false;
        }
        // The follow-up lock protects its own read of the durable status, even
        // when the first observation failed.
        return true;
    }

    private async Task<(bool Advanced, bool Commit)> SaveCommitAsync(PublicationKey key, CancellationToken ct)
    {
        var publication = await FindAsync(key, ct);
        if (publication?.Status != "committing")
        {
            return (true, false);
        }
        if (!await commit.TryApplyAsync(publication, ct))
        {
            return (false, false);
        }
        await db.SaveChangesAsync(ct);
        return (true, true);
    }

    internal async Task CompleteAsync(PublicationKey key, CancellationToken ct)
    {
        // Inline completion and the dispatcher can see the same committed receipt.
        // Serialize deliveries without taking the form's lock across a custom stage.
        var (saved, unconfirmed) = await formLock.ExecuteFollowUpAsync<PublicationRun, bool>(
            key, (writer, token) => writer.CompleteOnceAsync(key, token), ct);
        if (!saved || unconfirmed)
        {
            await FailStageAsync(key, "published", ct);
        }
    }

    private async Task<(bool Saved, bool Commit)> CompleteOnceAsync(PublicationKey key, CancellationToken ct)
    {
        var publication = await FindAsync(key, ct);
        return publication?.Status == "published" ? await followUp.SaveAsync(publication, ct) : (true, false);
    }

    internal Task FailStageAsync(PublicationKey key, string expectedStatus, CancellationToken ct) =>
        FailWhenAsync(key, status => status == expectedStatus, ct);

    internal Task StopDisabledJobAsync(PublicationKey key, PublicationPhase phase, CancellationToken ct) =>
        FailWhenAsync(key, status => phase == PublicationPhase.BeforeCommit
            ? status is "queued" or "checking" : status is "committing" or "published", ct);

    private async Task FailWhenAsync(PublicationKey key, Predicate<string> belongsToStage, CancellationToken ct) =>
        await formLock.ExecuteAsync<PublicationRun, bool>(
            (key.TenantId, key.FormId), (writer, token) => writer.SaveFailureAsync(key, belongsToStage, token), ct);

    private async Task<(bool, bool)> SaveFailureAsync(PublicationKey key, Predicate<string> belongsToStage, CancellationToken ct)
    {
        var publication = await FindAsync(key, ct);
        if (publication is null || !belongsToStage(publication.Status))
        {
            return (false, false);
        }
        publication.Fail();
        await db.SaveChangesAsync(ct);
        return (true, true);
    }
}
