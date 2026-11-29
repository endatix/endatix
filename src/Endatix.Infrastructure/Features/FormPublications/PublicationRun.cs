using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record PublicationKey(long TenantId, long FormId, long Id);

internal sealed class PublicationRun(AppDbContext db, PublicationStages stages, PublicationLock formLock,
    PublicationCommit commit, IPublisher events)
{
    private Task<FormPublication?> FindAsync(PublicationKey key, CancellationToken ct) =>
        db.Set<FormPublication>().SingleOrDefaultAsync(p => p.TenantId == key.TenantId && p.FormId == key.FormId && p.Id == key.Id, ct);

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
            db.ChangeTracker.Clear();
        }
        await FailStageAsync(key, "committing", ct);
    }

    private async Task<bool> CommitOnceAsync(PublicationKey key, CancellationToken ct)
    {
        if (!await SaveCommitAsync(key, ct))
        {
            return false;
        }
        await CompleteAsync(key, ct);
        return true;
    }

    private async Task<bool> SaveCommitAsync(PublicationKey key, CancellationToken ct)
    {
        await using var transaction = await formLock.BeginAsync(key.FormId, ct);
        var publication = await FindAsync(key, ct);
        if (publication?.Status != "committing")
        {
            return true;
        }
        if (!await commit.TryApplyAsync(publication, ct))
        {
            return false;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    internal async Task CompleteAsync(PublicationKey key, CancellationToken ct)
    {
        // A disabled job can terminate the operation while a follow-up is running.
        // The status token arbitrates the terminal write without holding the form lock across a stage.
        db.ChangeTracker.Clear();
        var publication = await FindAsync(key, ct);
        if (publication?.Status != "published")
        {
            return;
        }
        if (await FinishFollowUpAsync(publication, ct))
        {
            publication.Complete();
        }
        else
        {
            publication.Fail();
        }
        await SaveTerminalAsync(publication, ct);
    }

    private async Task SaveTerminalAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException conflict) when (conflict.Entries is [{ Entity: FormPublication }])
        {
            await db.Entry(publication).ReloadAsync(ct);
            if (publication.CompletedAt is null)
            {
                throw;
            }
        }
    }

    private async Task<bool> FinishFollowUpAsync(FormPublication publication, CancellationToken ct)
    {
        if (publication.Outcome == "published")
        {
            await events.Publish(new FormDefinitionChangedEvent(publication.FormId), ct);
        }
        var after = await stages.RunAsync(publication, PublicationPhase.AfterCommit, ct);
        return after.IsSuccess;
    }

    internal Task FailStageAsync(PublicationKey key, string expectedStatus, CancellationToken ct) =>
        FailWhenAsync(key, status => status == expectedStatus, ct);

    internal Task StopDisabledJobAsync(PublicationKey key, PublicationPhase phase, CancellationToken ct) =>
        FailWhenAsync(key, status => phase == PublicationPhase.BeforeCommit
            ? status is "queued" or "checking" : status is "committing" or "published", ct);

    private async Task FailWhenAsync(PublicationKey key, Predicate<string> belongsToStage, CancellationToken ct)
    {
        // A failed commit can leave the unsaved definition and its revision tracked.
        db.ChangeTracker.Clear();
        await using var transaction = await formLock.BeginAsync(key.FormId, ct);
        var publication = await FindAsync(key, ct);
        if (publication is not null && belongsToStage(publication.Status))
        {
            publication.Fail();
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

}
