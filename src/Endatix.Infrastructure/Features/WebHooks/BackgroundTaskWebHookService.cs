using Endatix.Core.Features.WebHooks;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Handles the queuing of WebHook messages for asynchronous processing in the background.
/// </summary>
public class BackgroundTaskWebHookService(
    ILogger<BackgroundTaskWebHookService> logger,
    IBackgroundTasksQueue backgroundQueue,
    WebHookEventConfigReader configReader,
    WebHookServer httpServer) : IWebHookService
{

    /// <summary>
    /// Initiates the asynchronous processing of a WebHook message by adding it to the background queue.
    /// </summary>
    /// <param name="tenantId">The tenant ID for which to process the webhook.</param>
    /// <param name="message">The WebHook message to be processed in the background.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="formId">Optional form ID to use form-specific webhook configuration.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task EnqueueWebHookAsync<TPayload>(long tenantId, WebHookMessage<TPayload> message, CancellationToken cancellationToken, long? formId = null) where TPayload : notnull
    {
        var eventConfig = await configReader.GetEventConfigAsync(new WebHookEventLookup(tenantId, message.operation.EventName, formId), cancellationToken);
        if (eventConfig == null || !eventConfig.IsEnabled)
        {
            logger.LogWebHookEventSkipped(message.operation.EventName);
            return;
        }

        var endpoints = eventConfig.WebHookEndpoints;
        if (endpoints == null || !endpoints.Any())
        {
            logger.LogWebHookNoEndpoints(message.operation.EventName);
            return;
        }

        foreach (var endpoint in endpoints)
        {
            await backgroundQueue.EnqueueAsync(async token =>
            {
                var instructions = TaskInstructions.FromWebHookEndpointConfig(endpoint, formId);
                await httpServer.FireWebHookAsync(message, instructions, token);
            });
        }
    }
}
