using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.UseCases.FormDrafts;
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
        return await RunClaimedAsync(claim, receipt, ct);
    }

    private async Task<(bool, bool)> RunClaimedAsync(ClaimedStage claim, FormPublication receipt, CancellationToken ct)
    {
        var transaction = db.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(SAVEPOINT, ct);
        attempt.PreventReplay();
        if (await TrySaveAsync(claim, receipt, ct))
        {
            return (false, true);
        }
        // The claim was committed before effects began. Keep the delivery lock while
        // undoing stage writes and recording failure intent.
        await RollBackStageAsync(ct);
        return await RequestFailureAsync(claim.Delivery, ct);
    }

    private async Task<bool> TrySaveAsync(ClaimedStage claim, FormPublication receipt, CancellationToken ct)
    {
        try
        {
            return await CompleteStageAsync(claim, receipt, ct);
        }
        catch (DbUpdateConcurrencyException error) when (error.Entries is [{ Entity: FormPublication }])
        {
            return false;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogError(error, "Stage {Phase} failed for publication {PublicationId}", claim.Delivery.Phase, receipt.Id);
            return false;
        }
    }

    private async Task<bool> SaveAsync(FormPublication receipt, CancellationToken ct)
    {
        PublicationProgress.ClearClaim(db, receipt);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> CompleteStageAsync(ClaimedStage claim, FormPublication receipt, CancellationToken ct)
    {
        if (claim.Delivery.Phase == PublicationPhase.AfterCommit)
        {
            return await FollowUpAsync(receipt, ct) && await SaveAsync(receipt, ct);
        }
        var checkedReceipt = await CheckAsync(claim, receipt, ct);
        return checkedReceipt is not null && await SaveAsync(checkedReceipt, ct);
    }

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

    private async Task<FormPublication?> CheckAsync(ClaimedStage claim, FormPublication receipt, CancellationToken ct)
    {
        var result = await stages.RunAsync(receipt, PublicationPhase.BeforeCommit, ct);
        if (!result.IsSuccess || result.Value is not { } report)
        {
            return null;
        }
        receipt.FinishCheck(report);
        return receipt.Status == "refused" ? await RestoreRefusalAsync(claim, report, ct) : receipt;
    }

    private async Task<FormPublication?> RestoreRefusalAsync(ClaimedStage claim, FormCheckReport report, CancellationToken ct)
    {
        await RollBackStageAsync(ct);
        var receipt = await PublicationLock.VisibleRows(db, claim.Delivery.Key).SingleOrDefaultAsync(ct);
        if (receipt?.Status != claim.Delivery.Expected || PublicationProgress.ClaimUntil(db, receipt) != claim.Until ||
            PublicationProgress.FailureIntent(db, receipt) is not null)
        {
            return null;
        }
        // Keep the report from the frozen check, not the stage's database writes.
        receipt.FinishCheck(report);
        return receipt;
    }

    private async Task RollBackStageAsync(CancellationToken ct)
    {
        await db.Database.CurrentTransaction!.RollbackToSavepointAsync(SAVEPOINT, ct);
        db.ChangeTracker.Clear();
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
