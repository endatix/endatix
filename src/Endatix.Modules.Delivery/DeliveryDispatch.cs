using System.Globalization;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Delivery;

internal sealed record RunPayload(long DeliveryId, int Run) : IBackgroundJobPayload
{
    public static string JobType => "DeliveryRun";
}

internal sealed record PendingRun(long TenantId, long DeliveryId, int Run, long? RequestedBy)
{
    internal DeliveryRun Identity => new(TenantId, DeliveryId, Run);
    internal BackgroundJobRequest Request() => BackgroundJobRequest.Create(
        new RunPayload(DeliveryId, Run), TenantId, RequestedBy,
        dedupKey: string.Create(CultureInfo.InvariantCulture, $"delivery:{DeliveryId}:{Run}"));
}

internal sealed class DeliveryDispatch(DeliveryDbContext db, IBackgroundJobQueue queue, DeliveryWrites writes)
{
    private IQueryable<DeliveryRecord> Waiting => db.Deliveries.AsNoTracking()
        .Where(row => row.Status == "pending" && row.CurrentJobId == null);

    internal Task<List<DeliveryRun>> NextAsync(long afterId, int size, CancellationToken ct) =>
        Waiting.Where(row => row.Id > afterId).OrderBy(row => row.Id).Take(size)
            .Select(row => new DeliveryRun(row.TenantId, row.Id, row.Run)).ToListAsync(ct);

    internal async Task EnqueueAsync(IReadOnlyList<DeliveryRun> expected, CancellationToken ct)
    {
        foreach (var tenant in expected.GroupBy(run => run.TenantId))
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tenant.Key);
            var ids = tenant.Select(run => run.DeliveryId).ToArray();
            var pending = await Waiting.Where(row => row.TenantId == tenant.Key && ids.Contains(row.Id))
                .Select(row => new PendingRun(row.TenantId, row.Id, row.Run, row.CurrentRunResendUserId)).ToListAsync(ct);
            var matches = tenant.ToHashSet();
            await DispatchAsync(pending.Where(row => matches.Contains(row.Identity)).ToList(), ct);
        }
    }

    private async Task DispatchAsync(List<PendingRun> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }
        var jobs = await queue.EnqueueManyAsync(batch.Select(row => row.Request()).ToList(), ct);
        for (var i = 0; i < jobs.Count; i++)
        {
            await writes.BindAsync(new(batch[i].Identity, jobs[i]), ct);
        }
    }
}

internal sealed class PendingDispatch(DeliveryDispatch dispatch, [FromKeyedServices(typeof(PendingDispatch))] ScanCursor cursor) : IRecurringJob
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var batch = await dispatch.NextAsync(cursor.AfterId, ScanCursor.BATCH_SIZE, cancellationToken);
        try
        {
            await dispatch.EnqueueAsync(batch, cancellationToken);
        }
        finally
        {
            // A failed page is visited on the next lap without starving later deliveries.
            cursor.Advance(batch.Count, batch.LastOrDefault()?.DeliveryId ?? 0);
        }
    }
}
