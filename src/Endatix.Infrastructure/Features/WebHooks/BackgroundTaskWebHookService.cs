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
        var resolved = await configReader.ResolveAsync(new(tenantId, message.operation.EventName, formId), cancellationToken);
        if (resolved.Event is not { IsEnabled: true } eventConfig)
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
            var instructions = TaskInstructions.ForDestination(endpoint, resolved.Bind(WebHookEndpointKey.Of(endpoint.Url)));
            await backgroundQueue.EnqueueAsync(async token =>
            {
                await httpServer.FireWebHookAsync(message, instructions, token);
            });
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeliverWebHookAsync<TPayload>(long tenantId, WebHookMessage<TPayload> message, CancellationToken cancellationToken, long? formId = null) where TPayload : notnull
    {
        var resolved = await configReader.ResolveAsync(new(tenantId, message.operation.EventName, formId), cancellationToken);
        if (resolved.Event is not { IsEnabled: true } eventConfig)
        {
            logger.LogTrace("WebHook for {EventName} event is disabled or not configured. Nothing to deliver.", message.operation.EventName);
            return true;
        }

        var endpoints = eventConfig.WebHookEndpoints;
        if (endpoints == null || !endpoints.Any())
        {
            logger.LogTrace("No webhook endpoints found for {EventName} event. Nothing to deliver.", message.operation.EventName);
            return true;
        }

        // Deliver to every endpoint and AWAIT each result (no background queue). All-or-nothing: if any
        // endpoint fails (a refused one is settled), report failure so the caller (the outbox relay) retries the whole row — duplicate
        // deliveries to already-succeeded endpoints are absorbed by the X-Endatix-Hook-Id dedup header.
        var allDelivered = true;
        foreach (var endpoint in endpoints)
        {
            var instructions = TaskInstructions.ForDestination(endpoint, resolved.Bind(WebHookEndpointKey.Of(endpoint.Url)));
            var outcome = await httpServer.FireWebHookAsync(message, instructions, cancellationToken);
            if (outcome == WebHookDeliveryOutcome.Failed)
            {
                allDelivered = false;
                logger.LogWarning("Webhook delivery failed for {EventName} (hook id {Id}).", message.operation.EventName, message.id);
            }
        }

        return allDelivered;
    }
}
