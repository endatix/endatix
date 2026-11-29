using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

/// <summary>The committed operation is the dispatch record. A restart between admission and enqueue
/// cannot strand a form. Queue deduplication also covers two hosts discovering the same operation.</summary>
internal sealed class PublicationWorker(IServiceScopeFactory scopes, PublicationAvailability availability,
    ILogger<PublicationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!availability.Enabled)
        {
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await DispatchPageAsync(stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Could not dispatch form publications");
            }
        }
    }

    private long _cursor;

    private async Task DispatchPageAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pending = await db.Set<FormPublication>().Where(p => p.TenantId > 0 && p.CompletedAt == null && p.Id > _cursor &&
            db.Forms.Any(f => f.Id == p.FormId && f.TenantId == p.TenantId))
            .OrderBy(p => p.Id).Take(50).Select(p => new { p.Id, p.FormId, p.TenantId, p.Status }).ToListAsync(ct);
        foreach (var row in pending)
        {
            _cursor = row.Id;
            await DispatchAsync(new(row.TenantId, row.FormId, row.Id), row.Status, ct);
        }
        if (pending.Count < 50)
        {
            _cursor = 0;
        }
    }

    private async Task DispatchAsync(PublicationKey key, string status, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dispatch = scope.ServiceProvider.GetRequiredService<IPublicationDispatch>();
        await dispatch.AdvanceAsync(key, status, ct);
    }
}
