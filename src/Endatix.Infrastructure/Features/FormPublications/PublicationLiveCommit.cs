using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationLiveCommit(AppDbContext db, PublicationLock formLock,
    PublicationCommit commit, PublicationFailures failures, IPublisher events)
{
    private const string COMMITTING = "committing";
    private sealed record CommitClaim(PublicationKey Key, DateTime Until);

    internal async Task RunAsync(PublicationKey key, CancellationToken ct)
    {
        var (reservation, unconfirmed) = await formLock.ExecuteAsync<PublicationLiveCommit, Reservation>(
            (key.TenantId, key.FormId), (writer, token) => writer.ReserveAsync(key, token), ct);
        if (unconfirmed || reservation.State == ReservationState.Waiting)
        {
            throw PublicationRetryException.StagePending();
        }
        if (reservation.State == ReservationState.FailurePending)
        {
            await FailAsync(key, (reservation.Until, PublicationProgress.STAGE_FAILURE), ct);
        }
        if (reservation.State == ReservationState.Owned)
        {
            await CommitOwnedAsync(new(key, reservation.Until!.Value), ct);
        }
    }

    private async Task<(Reservation, bool)> ReserveAsync(PublicationKey key, CancellationToken ct)
    {
        var receipt = await FindAsync(key, ct);
        if (receipt.Status != COMMITTING)
        {
            return (new(ReservationState.Skipped), false);
        }
        return await ClaimReceiptAsync(receipt, ct);
    }

    private async Task<(Reservation, bool)> ClaimReceiptAsync(FormPublication receipt, CancellationToken ct)
    {
        var until = PublicationProgress.ClaimUntil(db, receipt);
        if (PublicationProgress.FailureIntent(db, receipt) is not null || until <= DateTime.UtcNow)
        {
            return (new(ReservationState.FailurePending, until), false);
        }
        if (until is not null)
        {
            return (new(ReservationState.Waiting), false);
        }
        // A lost writer never grants another live attempt, even if its transaction
        // rolled back before it could leave a failure intent.
        var deadline = PublicationProgress.ClaimDeadline(TimeSpan.FromSeconds(PublicationProgress.COMMIT_CLAIM_SECONDS));
        PublicationProgress.Claim(db, receipt, deadline);
        await db.SaveChangesAsync(ct);
        return (new(ReservationState.Owned, deadline), true);
    }

    private async Task CommitOwnedAsync(CommitClaim claim, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (await CommitOnceAsync(claim, ct))
            {
                return;
            }
        }
        await FailAsync(claim.Key, (claim.Until, PublicationProgress.STAGE_FAILURE), ct);
    }

    private async Task<bool> CommitOnceAsync(CommitClaim claim, CancellationToken ct)
    {
        var key = claim.Key;
        var (decision, unconfirmed) = await formLock.ExecuteAsync<PublicationLiveCommit, CommitDecision>(
            (key.TenantId, key.FormId), (writer, token) => writer.SaveCommitAsync(claim, token), ct);
        if (unconfirmed || decision == CommitDecision.FailurePending)
        {
            await FailAsync(key, (claim.Until, PublicationProgress.STAGE_FAILURE), ct);
        }
        if (!unconfirmed && decision == CommitDecision.Applied)
        {
            // Invalidate cached access as soon as the version is live, as the legacy writers do. The follow-up stage
            // repeats it (idempotent) for a commit whose acknowledgement was lost.
            await events.Publish(new FormDefinitionChangedEvent(key.FormId), ct);
        }
        return decision != CommitDecision.Changed;
    }

    private async Task<(CommitDecision, bool)> SaveCommitAsync(CommitClaim claim, CancellationToken ct)
    {
        var receipt = await FindAsync(claim.Key, ct);
        if (receipt.Status != COMMITTING || PublicationProgress.ClaimUntil(db, receipt) != claim.Until)
        {
            return (CommitDecision.Skipped, false);
        }
        if (claim.Until <= DateTime.UtcNow || PublicationProgress.FailureIntent(db, receipt) is not null)
        {
            return (CommitDecision.FailurePending, false);
        }
        return await ApplyCommitAsync(receipt, ct);
    }

    private async Task<(CommitDecision, bool)> ApplyCommitAsync(FormPublication receipt, CancellationToken ct)
    {
        var decision = await commit.TryApplyAsync(receipt, ct);
        if (decision == CommitDecision.Changed)
        {
            return (decision, false);
        }
        RecordCommitDecision(receipt, decision);
        await db.SaveChangesAsync(ct);
        return (decision, true);
    }

    private void RecordCommitDecision(FormPublication receipt, CommitDecision decision)
    {
        if (decision == CommitDecision.ReviewRequired)
        {
            // Settling an old decision must not replay checks or extension effects.
            receipt.RefuseUnverifiedCommit();
        }
        PublicationProgress.ClearClaim(db, receipt);
    }

    private async Task<FormPublication> FindAsync(PublicationKey key, CancellationToken ct) =>
        await PublicationLock.VisibleRows(db, key).SingleOrDefaultAsync(ct) ?? throw PublicationRetryException.FailureUnresolved();

    private Task FailAsync(PublicationKey key, (DateTime? Until, string Reason) failure, CancellationToken ct) =>
        failures.EnsureAsync(key, new FailureCondition(status => status == COMMITTING, failure.Reason, failure.Until), ct);

    private enum ReservationState { Skipped, Owned, Waiting, FailurePending }
    private readonly record struct Reservation(ReservationState State, DateTime? Until = null);
}
