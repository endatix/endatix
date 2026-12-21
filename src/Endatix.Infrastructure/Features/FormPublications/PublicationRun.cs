using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record PublicationKey(long TenantId, long FormId, long Id);

internal sealed class PublicationRun(PublicationLiveCommit live,
    PublicationStageDelivery stages, PublicationFailures failures)
{
    internal Task CheckAsync(PublicationKey key, CancellationToken ct) =>
        stages.RunAsync(new(key, PublicationPhase.BeforeCommit), ct);

    internal async Task CommitAsync(PublicationKey key, CancellationToken ct)
    {
        await CommitLiveAsync(key, ct);
        await CompleteAsync(key, ct);
    }

    internal Task CommitLiveAsync(PublicationKey key, CancellationToken ct) => live.RunAsync(key, ct);

    internal Task CompleteAsync(PublicationKey key, CancellationToken ct) =>
        stages.RunAsync(new(key, PublicationPhase.AfterCommit), ct);

    internal Task FailStageAsync(PublicationKey key, string expectedStatus, CancellationToken ct) =>
        failures.EnsureAsync(key, status => status == expectedStatus, ct);
}
