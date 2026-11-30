using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryTargets(IEnumerable<IDeliveryTarget> registrations)
{
    private readonly Dictionary<string, IDeliveryTarget> _targets = registrations.ToDictionary(t => t.TargetKind, StringComparer.Ordinal);
    internal IDeliveryTarget Get(string kind) => _targets[kind];
    internal bool MayRepeat(string kind) => _targets.TryGetValue(kind, out var target) && !target.AtMostOnce;
}

internal sealed class DeliveryWorker(DeliveryWrites writes, DeliveryAttempts attempts, DeliveryPreparation preparation) : IDeliveryWorkerPort
{
    public Task<DeliveryClaim?> ClaimAsync(RunBinding binding, CancellationToken ct) =>
        writes.UpdateAsync(binding.Delivery, async row =>
        {
            if (row is null || !writes.CanBind(row, binding) || !await CanPrepareAsync(row, ct))
            {
                return null;
            }

            var input = await writes.ReadMessageAsync(row, ct);
            return new DeliveryClaim(binding, row.Destination, input);
        }, ct);

    private async Task<bool> CanPrepareAsync(DeliveryRecord row, CancellationToken ct)
    {
        if (row.Status != "sending")
        {
            return true;
        }

        if (await attempts.LatestAsync(row, ct) is not { Outcome: null } open)
        {
            return false;
        }

        attempts.CloseLost(row, open, "retrying");
        return row.Status == "retrying";
    }

    public Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct) => preparation.PrepareAsync(claim, ct);

    public Task<long?> OpenAttemptAsync(DeliveryClaim claim, AttemptDetails details, CancellationToken ct) =>
        writes.UpdateAsync<long?>(claim.Binding.Delivery, async row =>
            row?.Ready(claim.Binding) == true ? await attempts.OpenAsync(row, details, ct) : null, ct);

    public Task<JobOutcome> ReportAsync(AttemptBinding binding, SendOutcome outcome, CancellationToken ct) =>
        writes.UpdateAsync(binding.Run.Delivery, async row =>
        {
            if (row?.Status != "sending" || row.CurrentJobId != binding.Run.JobId)
            {
                return JobOutcome.Success;
            }

            var latest = await attempts.LatestAsync(row, ct);
            if (latest is not { Outcome: null } || latest.Id != binding.AttemptId)
            {
                return JobOutcome.Success;
            }

            return attempts.Report(row, latest, outcome);
        }, ct);
}
