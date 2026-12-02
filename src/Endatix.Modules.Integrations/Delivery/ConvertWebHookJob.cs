using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Integrations.Delivery;

// Replaces the legacy handler for its existing Jobs type only after the handoff.
internal sealed partial class ConvertWebHookJob(WebHookConversion conversion, ILogger<ConvertWebHookJob> logger)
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
            LogUnreadable(logger, ex.GetType().Name, job.JobId);
            return new JobOutcome.Failed("The original webhook configuration or event is unreadable.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Do not retain provider messages, credentials or event data in Jobs; the type alone goes to the log.
            LogRetrying(logger, ex.GetType().Name, job.JobId);
            return new JobOutcome.Retry();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Converting legacy webhook job {JobId} failed for good: {Fault}. Its stored configuration or event is unreadable.")]
    private static partial void LogUnreadable(ILogger logger, string fault, long jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Converting legacy webhook job {JobId} failed with {Fault}; it will be retried.")]
    private static partial void LogRetrying(ILogger logger, string fault, long jobId);
}
