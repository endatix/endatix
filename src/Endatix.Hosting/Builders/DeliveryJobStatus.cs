using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Jobs.Features.GetJob;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Builders;

internal sealed class DeliveryJobStatus(ISender sender, ILogger<DeliveryJobStatus> logger) : IDeliveryJobStatus
{
    public async Task<bool> IsDeadLetteredAsync(RunBinding binding, string expectedJobType, CancellationToken ct)
    {
        var result = await sender.Send(new GetJobQuery(binding.Delivery.TenantId, binding.JobId), ct);
        if (!result.IsSuccess)
        {
            logger.LogWarning("Jobs status unavailable for delivery {DeliveryId}, run {Run}, job {JobId}: {Status}",
                binding.Delivery.DeliveryId, binding.Delivery.Run, binding.JobId, result.Status);
            return false;
        }
        return result.Value.Id == binding.JobId && result.Value.Type == expectedJobType
            && result.Value.Status == JobStatus.DeadLettered;
    }
}
