using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationFollowUp(AppDbContext db, PublicationStages stages, IPublisher events, ILogger<PublicationFollowUp> logger)
{
    private const string STAGE_SAVEPOINT = "PublicationFollowUp";

    internal async Task<(bool Saved, bool Commit)> SaveAsync(FormPublication publication, CancellationToken ct)
    {
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(STAGE_SAVEPOINT, ct);
        var key = new PublicationKey(publication.TenantId, publication.FormId, publication.Id);
        try
        {
            if (!await TryCompleteAsync(publication, ct))
            {
                await RollBackAndFailAsync(transaction, key, ct);
            }
            return (true, true);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // The execution strategy must not replay effects to retry the terminal write.
            logger.LogError(error, "Could not finalize publication {PublicationId}", publication.Id);
            return (false, false);
        }
    }

    private async Task<bool> TryCompleteAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            return await RunAsync(publication, ct) && await SaveCompletionAsync(publication, ct);
        }
        catch (DbUpdateConcurrencyException conflict) when (conflict.Entries is [{ Entity: FormPublication }])
        {
            // A disabled delivery can stop the operation without waiting on a stage.
            return false;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogError(error, "Follow-up stage failed for publication {PublicationId}", publication.Id);
            return false;
        }
    }

    private async Task<bool> SaveCompletionAsync(FormPublication publication, CancellationToken ct)
    {
        publication.Complete();
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> RunAsync(FormPublication publication, CancellationToken ct)
    {
        if (publication.Outcome == "published")
        {
            await events.Publish(new FormDefinitionChangedEvent(publication.FormId), ct);
        }
        var after = await stages.RunAsync(publication, PublicationPhase.AfterCommit, ct);
        return after.IsSuccess;
    }

    private async Task RollBackAndFailAsync(IDbContextTransaction transaction, PublicationKey key, CancellationToken ct)
    {
        // Keep the follow-up lock while undoing both saved and tracked stage writes.
        await transaction.RollbackToSavepointAsync(STAGE_SAVEPOINT, ct);
        db.ChangeTracker.Clear();
        var publication = await PublicationLock.Rows(db, key).SingleOrDefaultAsync(ct);
        if (publication?.Status != "published")
        {
            return;
        }
        publication.Fail();
        await SaveFailureAsync(publication, ct);
    }

    private async Task SaveFailureAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException conflict) when (conflict.Entries is [{ Entity: FormPublication }])
        {
            await db.Entry(publication).ReloadAsync(ct);
            if (db.Entry(publication).State != EntityState.Detached && publication.CompletedAt is null)
            {
                throw;
            }
        }
    }
}
