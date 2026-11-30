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
            && (d.Status == "sending" || d.Status == "retrying" || d.Status == "pending")).OrderBy(d => d.Id).Take(ScanCursor.BATCH_SIZE)
            .Select(d => new { Binding = new RunBinding(new(d.TenantId, d.Id, d.Run), d.CurrentJobId!.Value), d.TargetKind })
            .ToListAsync(cancellationToken);
        foreach (var binding in bindings)
        {
            await check.CheckAsync(binding.Binding, binding.TargetKind, cancellationToken);
        }

        cursor.Advance(bindings.Count, bindings.LastOrDefault()?.Binding.Delivery.DeliveryId ?? 0);
    }
}

internal sealed class ExhaustionCheck(IDeliveryJobStatus jobs, DeliveryExhaustion exhaustion, ILogger<ExhaustionCheck> logger)
{
    internal async Task CheckAsync(RunBinding binding, string targetKind, CancellationToken ct)
    {
        binding = exhaustion.ForTarget(binding, targetKind);
        try
        {
            if (await jobs.IsDeadLetteredAsync(binding, binding.JobType, ct))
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

internal sealed class DeliveryRetention(DeliveryDbContext db, DeliveryWrites writes, IDateTimeProvider clock) : IRecurringJob
{
    private const int BATCH_SIZE = 500;
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var cutoff = now.AddDays(-30);
        var expired = await db.Deliveries.AsNoTracking().Where(d => d.CompletedAt <= cutoff)
            .OrderBy(d => d.Id).Take(BATCH_SIZE).Select(d => new DeliveryRun(d.TenantId, d.Id, d.Run)).ToListAsync(cancellationToken);
        foreach (var run in expired)
        {
            await writes.UpdateAsync(run, row => Task.FromResult(Expire(row, now)), cancellationToken);
        }
        await db.Messages.Where(m => !db.Deliveries.Any(d => d.MessageId == m.Id))
            .OrderBy(m => m.Id).Take(BATCH_SIZE).ExecuteDeleteAsync(cancellationToken);
        await db.Quotas.Where(q => q.WindowStart < now.AddDays(-1)).OrderBy(q => q.WindowStart)
            .Take(BATCH_SIZE).ExecuteDeleteAsync(cancellationToken);
    }

    private bool Expire(DeliveryRecord? row, DateTimeOffset now)
    {
        if (row?.CompletedAt is not { } completed || completed > now.AddDays(-30))
        {
            return false;
        }
        if (row.Status == "blocked")
        {
            row.Change("canceled", "blocked_expired", now);
        }
        else
        {
            db.Deliveries.Remove(row);
        }
        return true;
    }
}
