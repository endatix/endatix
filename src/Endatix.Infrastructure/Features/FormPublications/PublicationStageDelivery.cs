using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record StageDelivery(PublicationKey Key, PublicationPhase Phase)
{
    internal string Expected => Phase == PublicationPhase.BeforeCommit ? "checking" : "published";
    internal bool CanClaim(string status) => status == Expected || (Phase == PublicationPhase.BeforeCommit && status == "queued");
}

internal sealed record ClaimedStage(StageDelivery Delivery, DateTime Until);

internal sealed class PublicationStageDelivery(AppDbContext db, PublicationLock formLock, PublicationFailures failures)
{
    internal async Task RunAsync(StageDelivery delivery, CancellationToken ct)
    {
        var (claim, unconfirmed) = await formLock.ExecuteStageAsync<PublicationStageDelivery, ClaimResult>(
            delivery.Key, (writer, token) => writer.ClaimAsync(delivery, token), ct);
        RequireSettledClaim(claim.State, unconfirmed);
        if (claim.State == Claim.Skipped)
        {
            return;
        }
        if (claim.State == Claim.FailurePending || await RunClaimedAsync(new(delivery, claim.Until!.Value), ct))
        {
            await failures.EnsureAsync(delivery.Key, delivery.CanClaim, ct);
        }
    }

    private static void RequireSettledClaim(Claim state, bool unconfirmed)
    {
        if (unconfirmed || state == Claim.Waiting)
        {
            throw PublicationRetryException.StagePending();
        }
        if (state == Claim.Missing)
        {
            throw PublicationRetryException.FailureUnresolved();
        }
    }

    private async Task<bool> RunClaimedAsync(ClaimedStage claim, CancellationToken ct)
    {
        try
        {
            var (failure, uncertain) = await formLock.ExecuteStageAsync<PublicationStageWork, bool>(
                claim.Delivery.Key, (worker, token) => worker.RunAsync(claim, token), ct);
            return failure || uncertain;
        }
        catch (Exception error) when (error is not TransactionLockTimeoutException && !ct.IsCancellationRequested)
        {
            // A claim survives an interrupted transaction. Do not invoke the stage a second time.
            return true;
        }
    }

    private async Task<(ClaimResult, bool)> ClaimAsync(StageDelivery delivery, CancellationToken ct)
    {
        var receipt = await PublicationLock.VisibleRows(db, delivery.Key).SingleOrDefaultAsync(ct);
        return receipt is null ? (new(Claim.Missing), false) : await ClaimReceiptAsync(receipt, delivery, ct);
    }

    private async Task<(ClaimResult, bool)> ClaimReceiptAsync(FormPublication receipt, StageDelivery delivery, CancellationToken ct)
    {
        if (!delivery.CanClaim(receipt.Status))
        {
            return (new(Claim.Skipped), false);
        }
        if (PublicationProgress.FailureIntent(db, receipt) is not null)
        {
            return (new(Claim.FailurePending), false);
        }
        if (PublicationProgress.ClaimUntil(db, receipt) is { } until)
        {
            return (new(until <= DateTime.UtcNow ? Claim.FailurePending : Claim.Waiting), false);
        }
        return await WriteClaimAsync(receipt, ct);
    }

    private async Task<(ClaimResult, bool)> WriteClaimAsync(FormPublication receipt, CancellationToken ct)
    {
        if (receipt.Status == "queued")
        {
            receipt.BeginCheck();
        }
        // The grace window bridges the two transactions, not the stage runtime:
        // the delivery lock protects running effects even after the claim expires.
        var ticks = DateTime.UtcNow.AddSeconds(15).Ticks;
        var until = new DateTime(ticks - (ticks % TimeSpan.TicksPerMicrosecond), DateTimeKind.Utc);
        PublicationProgress.Claim(db, receipt, until);
        await db.SaveChangesAsync(ct);
        return (new(Claim.Owned, until), true);
    }

    private enum Claim { Missing, Skipped, Owned, Waiting, FailurePending }
    private readonly record struct ClaimResult(Claim State, DateTime? Until = null);
}
