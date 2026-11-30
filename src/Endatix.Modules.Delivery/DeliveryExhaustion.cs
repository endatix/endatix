using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryExhaustion(DeliveryWrites writes, DeliveryAttempts attempts,
    IDateTimeProvider clock) : IJobDeadLetterHandler
{
    public string JobType => RunPayload.JobType;

    internal RunBinding ForTarget(RunBinding binding, string kind) => binding with { JobType = writes.JobType(kind) };

    public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken)
    {
        if (job.Scope.TenantId is not { } tenant)
        {
            return Task.CompletedTask;
        }

        var payload = BackgroundJobPayloadSerializer.Deserialize<RunPayload>(job.PayloadJson);
        return FinalizeAsync(new(new(tenant, payload.DeliveryId, payload.Run), job.JobId) { JobType = job.JobType }, cancellationToken);
    }

    internal Task<bool> FinalizeAsync(RunBinding binding, CancellationToken ct) =>
        writes.UpdateAsync(binding.Delivery, async row =>
        {
            if (row?.CurrentJobId != binding.JobId || writes.JobType(row.TargetKind) != binding.JobType
                || row.Status is not ("sending" or "retrying" or "pending"))
            {
                return false;
            }

            var last = await attempts.LatestAsync(row, ct);
            if (row.Status == "sending" && last is { Outcome: null })
            {
                attempts.CloseLost(row, last, "dead_lettered");
                return true;
            }
            return await CloseWithoutOpenAttemptAsync(row, last, ct);
        }, ct);

    private async Task<bool> CloseWithoutOpenAttemptAsync(DeliveryRecord row, DeliveryAttempt? last, CancellationToken ct)
    {
        var eligible = (row.Status, last) switch
        {
            ("pending", null) => true,
            ("retrying", { Outcome: "retry" or "lost" }) => true,
            _ => false
        };
        if (!eligible || await attempts.HasOpenAsync(row, ct))
        {
            return false;
        }
        row.Exhaust(clock.UtcNow);
        return true;
    }
}
