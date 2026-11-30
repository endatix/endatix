using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryExhaustion(DeliveryWrites writes, DeliveryTargets targets, DeliveryAttempts attempts,
    IDateTimeProvider clock) : IJobDeadLetterHandler
{
    public string JobType => RunPayload.JobType;

    public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken)
    {
        if (job.JobType != JobType || job.Scope.TenantId is not { } tenant)
        {
            return Task.CompletedTask;
        }

        var payload = BackgroundJobPayloadSerializer.Deserialize<RunPayload>(job.PayloadJson);
        return FinalizeAsync(new(new(tenant, payload.DeliveryId, payload.Run), job.JobId), cancellationToken);
    }

    internal Task<bool> FinalizeAsync(RunBinding binding, CancellationToken ct) =>
        writes.UpdateAsync(binding.Delivery, async row =>
        {
            if (row?.CurrentJobId != binding.JobId || row.Status is not ("sending" or "retrying"))
            {
                return false;
            }

            var last = await attempts.LatestAsync(row, ct);
            if (row.Status == "sending" && last is { Outcome: null })
            {
                attempts.CloseLost(row, last, targets.Get(row.TargetKind).AtMostOnce ? "unknown" : "dead_lettered");
            }
            else if (!await CloseReportedRetryAsync(row, last, ct))
            {
                return false;
            }

            return true;
        }, ct);

    private async Task<bool> CloseReportedRetryAsync(DeliveryRecord row, DeliveryAttempt? last, CancellationToken ct)
    {
        if (row.Status != "retrying" || last?.Outcome != "retry" || await attempts.HasOpenAsync(row, ct))
        {
            return false;
        }
        row.Change("dead_lettered", "job_exhausted", clock.UtcNow);
        return true;
    }
}
