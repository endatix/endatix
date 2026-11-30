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
}

internal sealed class DeliveryWorker(DeliveryDbContext db, DeliveryWrites writes, DeliveryAttempts attempts,
    DeliveryTargets targets, IDateTimeProvider clock) : IDeliveryWorkerPort
{
    public Task<DeliveryClaim?> ClaimAsync(RunBinding binding, CancellationToken ct) =>
        writes.UpdateAsync(binding.Delivery, async row =>
        {
            if (row?.Bind(binding) != true || !await CanPrepareAsync(row, ct))
            {
                return null;
            }

            var message = await db.Messages.SingleAsync(m => m.TenantId == row.TenantId && m.Id == row.MessageId, ct);
            var input = new MessageInput(message.EventKey, message.EventType, message.ContentType, message.Content, message.OccurredAt);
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

        var target = targets.Get(row.TargetKind);
        attempts.CloseLost(row, open, target.AtMostOnce ? "unknown" : "retrying");
        return !target.AtMostOnce;
    }

    public async Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct)
    {
        var prepared = await targets.Get(claim.Destination.TargetKind).PrepareAsync(claim, ct);
        if (prepared is not Preparation.Ready)
        {
            await writes.UpdateAsync(claim.Binding.Delivery, row => Task.FromResult(
                Ready(row, claim.Binding) && ApplyPreparation(row!, prepared)), ct);
        }

        return prepared;
    }

    private bool ApplyPreparation(DeliveryRecord row, Preparation prepared)
    {
        switch (prepared)
        {
            case Preparation.Skip skip:
                row.Change("skipped", skip.Reason, clock.UtcNow);
                break;
            case Preparation.Block block:
                row.Change("blocked", block.Reason, clock.UtcNow);
                break;
            case Preparation.Defer defer:
                row.Schedule(defer.Until);
                break;
        }
        return true;
    }

    private static bool Ready(DeliveryRecord? row, RunBinding binding) =>
        row is { Status: "pending" or "retrying" } && row.CurrentJobId == binding.JobId;

    public Task<long?> OpenAttemptAsync(DeliveryClaim claim, AttemptDetails details, CancellationToken ct) =>
        writes.UpdateAsync<long?>(claim.Binding.Delivery, async row =>
            Ready(row, claim.Binding) ? await attempts.OpenAsync(row!, details, ct) : null, ct);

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

            return attempts.Report(row, latest, ResolveUncertain(row, outcome));
        }, ct);

    private SendOutcome ResolveUncertain(DeliveryRecord row, SendOutcome outcome) =>
        outcome is SendOutcome.Uncertain && !targets.Get(row.TargetKind).AtMostOnce
            ? new SendOutcome.Retry("send_uncertain") { HttpStatus = outcome.HttpStatus }
            : outcome;
}
