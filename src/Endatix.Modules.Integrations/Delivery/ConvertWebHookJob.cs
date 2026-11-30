using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Integrations.Delivery;

// Replaces the legacy handler for its existing Jobs type only after the handoff.
internal sealed class ConvertWebHookJob(WebHookConversion conversion, ILogger<ConvertWebHookJob> logger)
    : BackgroundJobHandler<WebHookDeliveryPayload>(logger)
{
    protected override async Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, WebHookDeliveryPayload payload, CancellationToken cancellationToken)
    {
        try
        {
            return await conversion.ConvertAsync(job.TenantId, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
        {
            return new JobOutcome.Failed("The original webhook configuration or event is unreadable.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Do not retain provider messages, credentials or event data in Jobs.
            return new JobOutcome.Retry();
        }
    }
}
