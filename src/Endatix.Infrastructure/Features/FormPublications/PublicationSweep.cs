using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

/// <summary>Advances every unfinished publication by one stage. The committed row is the dispatch record, so a restart
/// between admission and dispatch cannot strand a form, and the job dedup key covers two nodes finding the same row.</summary>
internal sealed class PublicationSweep(AppDbContext db, IServiceScopeFactory scopes, ILogger<PublicationSweep> logger) : IPeriodicSweep
{
    private const int PAGE = 50;

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        long cursor = 0;
        List<Pending> page;
        do
        {
            var after = cursor;
            page = await db.FormPublications
                .Where(p => p.TenantId > 0 && p.CompletedAt == null && p.Id > after &&
                    db.Forms.Any(f => f.Id == p.FormId && f.TenantId == p.TenantId))
                .OrderBy(p => p.Id).Take(PAGE).Select(p => new Pending(p.Id, p.FormId, p.TenantId, p.Status)).ToListAsync(cancellationToken);
            foreach (var row in page)
            {
                cursor = row.Id;
                await DispatchAsync(row, cancellationToken);
            }
        }
        while (page.Count == PAGE);
    }

    // Each publication in its own scope: the dispatch sets that publication's tenant. One publication that cannot advance
    // yet (a held claim, a busy lock) waits for the next pass without holding back the ones after it.
    private async Task DispatchAsync(Pending row, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dispatch = scope.ServiceProvider.GetRequiredService<IPublicationDispatch>();
        try
        {
            await dispatch.AdvanceAsync(new(row.TenantId, row.FormId, row.Id), row.Status, ct);
        }
        catch (PublicationRetryException)
        {
            // Expected while another delivery holds the claim or the lock: the next pass retries it.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not advance publication {PublicationId}; the next pass retries it", row.Id);
        }
    }

    private sealed record Pending(long Id, long FormId, long TenantId, string Status);
}

internal sealed class PublicationSweepService(IServiceScopeFactory scopes, ILogger<PublicationSweepService> logger)
    : PeriodicSweepService<PublicationSweep>(scopes, logger, _schedule)
{
    // A publication is a short interactive operation the editor waits for.
    private static readonly PeriodicSweepSchedule _schedule = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), "form publication dispatch");
}
