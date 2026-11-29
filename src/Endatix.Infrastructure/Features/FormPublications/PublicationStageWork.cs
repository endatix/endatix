using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationStageWork(AppDbContext db, PublicationStages stages, IPublisher events,
    PublicationAttempt attempt, ILogger<PublicationStageWork> logger)
{
    private const string SAVEPOINT = "PublicationStage";

    internal async Task<(bool NeedsFailure, bool Commit)> RunAsync(ClaimedStage claim, CancellationToken ct)
    {
        var delivery = claim.Delivery;
        var receipt = await PublicationLock.VisibleRows(db, delivery.Key).SingleOrDefaultAsync(ct);
        if (receipt is null)
        {
            return (true, false);
        }
        if (receipt.Status != delivery.Expected || PublicationProgress.ClaimUntil(db, receipt) != claim.Until)
        {
            return (false, false);
        }
        if (claim.Until <= DateTime.UtcNow || PublicationProgress.FailureIntent(db, receipt) is not null)
        {
            return (true, false);
        }
        return await RunClaimedAsync(delivery, receipt, ct);
    }

    private async Task<(bool, bool)> RunClaimedAsync(StageDelivery delivery, FormPublication receipt, CancellationToken ct)
    {
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(SAVEPOINT, ct);
        attempt.PreventReplay();
        if (await TrySaveAsync(receipt, delivery.Phase, ct))
        {
            return (false, true);
        }
        // The claim was committed before effects began. Keep the delivery lock while
        // undoing stage writes and recording failure intent.
        await transaction.RollbackToSavepointAsync(SAVEPOINT, ct);
        db.ChangeTracker.Clear();
        return await RequestFailureAsync(delivery, ct);
    }

    private async Task<bool> TrySaveAsync(FormPublication receipt, PublicationPhase phase, CancellationToken ct)
    {
        try
        {
            return await ApplyAsync(receipt, phase, ct) && await SaveAsync(receipt, ct);
        }
        catch (DbUpdateConcurrencyException error) when (error.Entries is [{ Entity: FormPublication }])
        {
            return false;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogError(error, "Stage {Phase} failed for publication {PublicationId}", phase, receipt.Id);
            return false;
        }
    }

    private async Task<bool> SaveAsync(FormPublication receipt, CancellationToken ct)
    {
        PublicationProgress.ClearClaim(db, receipt);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private Task<bool> ApplyAsync(FormPublication receipt, PublicationPhase phase, CancellationToken ct) =>
        phase == PublicationPhase.AfterCommit ? FollowUpAsync(receipt, ct) : CheckAsync(receipt, ct);

    private async Task<bool> FollowUpAsync(FormPublication receipt, CancellationToken ct)
    {
        if (receipt.Outcome == "published")
        {
            await events.Publish(new FormDefinitionChangedEvent(receipt.FormId), ct);
        }
        var result = await stages.RunAsync(receipt, PublicationPhase.AfterCommit, ct);
        if (!result.IsSuccess)
        {
            return false;
        }
        receipt.Complete();
        return true;
    }

    private async Task<bool> CheckAsync(FormPublication receipt, CancellationToken ct)
    {
        var result = await stages.RunAsync(receipt, PublicationPhase.BeforeCommit, ct);
        if (!result.IsSuccess || result.Value is not { } report)
        {
            return false;
        }
        receipt.FinishCheck(report);
        return true;
    }

    private async Task<(bool, bool)> RequestFailureAsync(StageDelivery delivery, CancellationToken ct)
    {
        var receipt = await PublicationLock.VisibleRows(db, delivery.Key).SingleOrDefaultAsync(ct);
        if (receipt?.Status != delivery.Expected)
        {
            return (false, false);
        }
        if (PublicationProgress.FailureIntent(db, receipt) is not null)
        {
            return (true, false);
        }
        PublicationProgress.RequestFailure(db, receipt, PublicationProgress.STAGE_FAILURE);
        await db.SaveChangesAsync(ct);
        return (true, true);
    }
}
