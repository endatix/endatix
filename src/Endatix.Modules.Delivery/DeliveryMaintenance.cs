using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Delivery;

internal sealed class ScanCursor
{
    internal const int BATCH_SIZE = 100;
    private long _afterId;
    internal long AfterId => Interlocked.Read(ref _afterId);
    internal void Advance(int count, long id) => Interlocked.Exchange(ref _afterId, count == BATCH_SIZE ? id : 0);
}

internal sealed class DeliveryReconciliation(DeliveryDbContext db, ExhaustionCheck check,
    [FromKeyedServices(typeof(DeliveryReconciliation))] ScanCursor cursor) : IRecurringJob
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var bindings = await db.Deliveries.AsNoTracking().Where(d => d.Id > cursor.AfterId && d.CurrentJobId != null
            && (d.Status == "sending" || d.Status == "retrying")).OrderBy(d => d.Id).Take(ScanCursor.BATCH_SIZE)
            .Select(d => new RunBinding(new(d.TenantId, d.Id, d.Run), d.CurrentJobId!.Value)).ToListAsync(cancellationToken);
        foreach (var binding in bindings)
        {
            await check.CheckAsync(binding, cancellationToken);
        }

        cursor.Advance(bindings.Count, bindings.LastOrDefault()?.Delivery.DeliveryId ?? 0);
    }
}

internal sealed class ExhaustionCheck(IDeliveryJobStatus jobs, DeliveryExhaustion exhaustion, ILogger<ExhaustionCheck> logger)
{
    internal async Task CheckAsync(RunBinding binding, CancellationToken ct)
    {
        try
        {
            if (await jobs.IsDeadLetteredAsync(binding, RunPayload.JobType, ct))
            {
                await exhaustion.FinalizeAsync(binding, ct);
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(binding, error.GetType().Name);
        }
    }

    // Provider exception messages can contain connection details.
    private void LogUnavailable(RunBinding binding, string errorType) =>
        logger.LogWarning("Could not reconcile delivery {DeliveryId}, run {Run}, job {JobId}: {ErrorType}",
            binding.Delivery.DeliveryId, binding.Delivery.Run, binding.JobId, errorType);
}

internal sealed class DeliveryRetention(DeliveryDbContext db, IDateTimeProvider clock) : IRecurringJob
{
    private const int BATCH_SIZE = 500;
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var cutoff = now.AddDays(-30);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Deliveries.Where(d => d.Status == "blocked" && d.CompletedAt <= cutoff)
            .OrderBy(d => d.Id).Take(BATCH_SIZE).ExecuteUpdateAsync(update => update
                .SetProperty(d => d.Status, "canceled").SetProperty(d => d.LastErrorCode, "blocked_expired")
                .SetProperty(d => d.CompletedAt, now), cancellationToken);
        await db.Deliveries.Where(d => d.Status != "blocked" && d.CompletedAt <= cutoff)
            .OrderBy(d => d.Id).Take(BATCH_SIZE).ExecuteDeleteAsync(cancellationToken);
        await db.Messages.Where(m => !db.Deliveries.Any(d => d.MessageId == m.Id))
            .OrderBy(m => m.Id).Take(BATCH_SIZE).ExecuteDeleteAsync(cancellationToken);
        await db.Quotas.Where(q => q.WindowStart < now.AddDays(-1)).OrderBy(q => q.WindowStart)
            .Take(BATCH_SIZE).ExecuteDeleteAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }
}
