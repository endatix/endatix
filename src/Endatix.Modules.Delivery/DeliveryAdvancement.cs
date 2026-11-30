using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryAdvancement(DeliveryDbContext db, DeliveryWrites writes, DeliveryDispatch dispatch)
{
    internal Task<Result<DeliveryRun>> ResendAsync(DeliveryRun expected, long userId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(userId);
        return writes.UpdateAsync(expected, row => Task.FromResult(Resend(row, userId)), ct);
    }

    private static Result<DeliveryRun> Resend(DeliveryRecord? row, long userId)
    {
        if (row is null)
        {
            return Result.Conflict("The delivery run no longer matches.");
        }

        if (row.LastErrorCode == "content_too_large")
        {
            return Result.Conflict("The original content exceeded the delivery limit and cannot be resent.");
        }

        if (row.Status is not ("sent" or "failed" or "dead_lettered" or "skipped"))
        {
            return Result.Conflict("This delivery is not eligible for resend.");
        }

        row.Advance(userId);
        return Result.Success(row.Identity);
    }

    public Task UnblockAsync(DeliveryProducer producer, CancellationToken ct) =>
        ChangeBlockedAsync(producer, Unblock, ct);

    public Task CancelAsync(DeliveryProducer producer, DateTimeOffset now, CancellationToken ct) =>
        ChangeBlockedAsync(producer, row => { row.Change("canceled", "revoked", now); return null; }, ct);

    private static DeliveryRun? Unblock(DeliveryRecord row)
    {
        row.Advance(null);
        return row.Identity;
    }

    private async Task ChangeBlockedAsync(DeliveryProducer producer, Func<DeliveryRecord, DeliveryRun?> change, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(producer.TenantId);
        var held = db.Deliveries.Where(d => d.TenantId == producer.TenantId && d.ProducerKind == producer.Kind
            && d.ProducerId == producer.Id && d.Status == "blocked");
        var lastId = await held.MaxAsync(d => (long?)d.Id, ct);
        long afterId = 0;
        while (afterId < lastId)
        {
            var batch = await held.Where(d => d.Id > afterId && d.Id <= lastId).OrderBy(d => d.Id)
                .Select(d => new DeliveryRun(d.TenantId, d.Id, d.Run)).Take(100).ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }
            afterId = batch[^1].DeliveryId;
            await ChangeBatchAsync(batch, change, ct);
        }
    }

    private async Task ChangeBatchAsync(List<DeliveryRun> batch, Func<DeliveryRecord, DeliveryRun?> change, CancellationToken ct)
    {
        List<DeliveryRun> advanced = [];
        foreach (var run in batch)
        {
            var next = await writes.UpdateAsync(run, row => Task.FromResult(row?.Status == "blocked" ? change(row) : null), ct);
            if (next is not null)
            {
                advanced.Add(next);
            }
        }
        if (advanced.Count > 0)
        {
            await dispatch.EnqueueAsync(advanced, ct);
        }
    }

}
