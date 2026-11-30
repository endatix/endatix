using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryJobHandler(IDeliveryWorkerPort port, DeliveryTargets targets, ILogger<DeliveryJobHandler> logger)
    : BackgroundJobHandler<RunPayload>(logger)
{
    protected override async Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, RunPayload payload, CancellationToken cancellationToken)
    {
        var binding = new RunBinding(new(job.TenantId, payload.DeliveryId, payload.Run), job.JobId);
        var claim = await port.ClaimAsync(binding, cancellationToken);
        if (claim is null)
        {
            return JobOutcome.Success;
        }

        return await ExecuteClaimAsync(claim, payload.ResendUserId, cancellationToken);
    }

    private async Task<JobOutcome> ExecuteClaimAsync(DeliveryClaim claim, long? resendUser, CancellationToken cancellationToken)
    {
        var prepared = await port.PrepareAsync(claim, cancellationToken);
        if (prepared is not Preparation.Ready ready)
        {
            return prepared is Preparation.Defer defer ? new JobOutcome.Defer(defer.Until) : JobOutcome.Success;
        }

        var attempt = await port.OpenAttemptAsync(claim, new(resendUser, ready.RequestHeaders), cancellationToken);
        if (!attempt.HasValue)
        {
            return JobOutcome.Success;
        }

        var outcome = await targets.Get(claim.Destination.TargetKind).SendAsync(ready.Request, cancellationToken);
        return await port.ReportAsync(new(claim.Binding, attempt.Value), outcome, cancellationToken);
    }
}
