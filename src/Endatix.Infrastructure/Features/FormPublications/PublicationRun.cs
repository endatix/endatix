using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record PublicationKey(long TenantId, long FormId, long Id);

internal sealed class PublicationRun(AppDbContext db, PublicationLock formLock,
    PublicationCommit commit, PublicationStageDelivery stages, PublicationFailures failures)
{
    internal Task CheckAsync(PublicationKey key, CancellationToken ct) =>
        stages.RunAsync(new(key, PublicationPhase.BeforeCommit), ct);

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
        var (decision, unconfirmed) = await formLock.ExecuteAsync<PublicationRun, CommitDecision>(
            (key.TenantId, key.FormId), (writer, token) => writer.SaveCommitAsync(key, token), ct);
        if (decision == CommitDecision.Changed)
        {
            return false;
        }
        if (unconfirmed || decision is CommitDecision.FailurePending or CommitDecision.NumberReconciliation)
        {
            var reason = decision == CommitDecision.NumberReconciliation ? PublicationProgress.NUMBER_FAILURE : PublicationProgress.STAGE_FAILURE;
            await failures.EnsureAsync(key, new FailureCondition(status => status == "committing", reason), ct);
        }
        await CompleteAsync(key, ct);
        return true;
    }

    private async Task<(CommitDecision, bool)> SaveCommitAsync(PublicationKey key, CancellationToken ct)
    {
        var publication = await PublicationLock.VisibleRows(db, key).SingleOrDefaultAsync(ct);
        if (publication?.Status != "committing")
        {
            return (CommitDecision.Skipped, false);
        }
        if (PublicationProgress.FailureIntent(db, publication) is not null)
        {
            return (CommitDecision.FailurePending, false);
        }
        return await ApplyCommitAsync(publication, ct);
    }

    private async Task<(CommitDecision, bool)> ApplyCommitAsync(FormPublication publication, CancellationToken ct)
    {
        var decision = await commit.TryApplyAsync(publication, ct);
        if (decision == CommitDecision.Changed)
        {
            return (decision, false);
        }
        if (decision == CommitDecision.NumberReconciliation)
        {
            PublicationProgress.RequestFailure(db, publication, PublicationProgress.NUMBER_FAILURE);
        }
        await db.SaveChangesAsync(ct);
        return (decision, true);
    }

    internal Task CompleteAsync(PublicationKey key, CancellationToken ct) =>
        stages.RunAsync(new(key, PublicationPhase.AfterCommit), ct);

    internal Task FailStageAsync(PublicationKey key, string expectedStatus, CancellationToken ct) =>
        failures.EnsureAsync(key, status => status == expectedStatus, ct);

    internal Task StopDisabledJobAsync(PublicationKey key, PublicationPhase phase, CancellationToken ct) =>
        failures.EnsureAsync(key, new FailureCondition(status => phase == PublicationPhase.BeforeCommit
            ? status is "queued" or "checking" : status is "committing" or "published", PublicationProgress.DISABLED_FAILURE), ct);

    internal async Task<bool> WasStoppedAsync(PublicationKey key, CancellationToken ct)
    {
        var stopped = await PublicationLock.VisibleRows(db, key)
            .Select(p => (bool?)(p.Status == "failed" && p.CompletedAt != null &&
                EF.Property<string?>(p, PublicationProgress.FAILURE_INTENT) == PublicationProgress.DISABLED_FAILURE))
            .SingleOrDefaultAsync(ct);
        return stopped ?? throw PublicationRetryException.FailureUnresolved();
    }
}
