using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record PublicationKey(long TenantId, long FormId, long Id);

internal sealed class PublicationRun(AppDbContext db, PublicationLiveCommit live,
    PublicationStageDelivery stages, PublicationFailures failures)
{
    internal Task CheckAsync(PublicationKey key, CancellationToken ct) =>
        stages.RunAsync(new(key, PublicationPhase.BeforeCommit), ct);

    internal async Task CommitAsync(PublicationKey key, CancellationToken ct)
    {
        await live.RunAsync(key, ct);
        await CompleteAsync(key, ct);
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
