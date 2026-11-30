using System.Globalization;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Delivery;

internal sealed record RunPayload(long DeliveryId, int Run, long? ResendUserId = null) : IBackgroundJobPayload
{
    public static string JobType => "DeliveryRun";
}

internal sealed class DeliveryPlanner(DeliveryPlanning planning, DeliveryDbContext db, DeliveryWrites writes,
    IBackgroundJobQueue queue, IDateTimeProvider clock) : IDeliveryPlanner
{
    public async Task<DeliveryRun> PlanAsync(DeliveryDestination destination, MessageInput message, CancellationToken ct)
    {
        var row = await planning.SaveAsync(destination, message, ct);
        if (row is { Run: 1, Status: "pending", CurrentJobId: null })
        {
            await EnqueueAsync(row.Identity, null, ct);
        }

        return row.Identity;
    }

    public async Task<Result<DeliveryRun>> ResendAsync(DeliveryRun expected, long userId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(userId);
        var result = await writes.UpdateAsync(expected, row => Task.FromResult(Resend(row)), ct);
        if (result.IsSuccess)
        {
            await EnqueueAsync(result.Value, userId, ct);
        }

        return result;
    }

    private static Result<DeliveryRun> Resend(DeliveryRecord? row)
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

        row.Advance();
        return Result.Success(row.Identity);
    }

    public Task UnblockAsync(DeliveryProducer producer, CancellationToken ct) =>
        ChangeBlockedAsync(producer, Unblock, ct);

    public Task CancelAsync(DeliveryProducer producer, CancellationToken ct) =>
        ChangeBlockedAsync(producer, row => { row.Change("canceled", "revoked", clock.UtcNow); return null; }, ct);

    private static DeliveryRun? Unblock(DeliveryRecord row)
    {
        row.Advance();
        return row.Identity;
    }

    private async Task ChangeBlockedAsync(DeliveryProducer producer, Func<DeliveryRecord, DeliveryRun?> change, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(producer.TenantId);
        var held = db.Deliveries.Where(d => d.TenantId == producer.TenantId && d.ProducerKind == producer.Kind
            && d.ProducerId == producer.Id && d.Status == "blocked").OrderBy(d => d.Id);
        while (await held.Select(d => new DeliveryRun(d.TenantId, d.Id, d.Run)).Take(100).ToListAsync(ct) is { Count: > 0 } batch)
        {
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
            await EnqueueBatchAsync(advanced, ct);
        }
    }

    private async Task EnqueueBatchAsync(List<DeliveryRun> runs, CancellationToken ct)
    {
        var jobs = await queue.EnqueueManyAsync(runs.Select(run => Request(run, null)).ToList(), ct);
        for (var i = 0; i < jobs.Count; i++)
        {
            await writes.BindAsync(new(runs[i], jobs[i]), ct);
        }
    }

    private async Task EnqueueAsync(DeliveryRun run, long? userId, CancellationToken ct)
    {
        var job = await queue.EnqueueAsync(Request(run, userId), ct);
        await writes.BindAsync(new(run, job), ct);
    }

    private static BackgroundJobRequest Request(DeliveryRun run, long? userId) =>
        BackgroundJobRequest.Create(new RunPayload(run.DeliveryId, run.Run, userId), run.TenantId, userId,
            dedupKey: string.Create(CultureInfo.InvariantCulture, $"delivery:{run.DeliveryId}:{run.Run}"));
}
