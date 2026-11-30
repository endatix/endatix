using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.BackgroundJobs.Handlers;

/// <summary>
/// Delivers one outbox event to one webhook endpoint, with one POST per attempt.
/// </summary>
/// <remarks>
/// <para>
/// Everything is read when the job runs: the event from its outbox row, scoped to the job's tenant, and the
/// endpoint from the current configuration, so a job that waited out a backoff sends to the endpoint as it is
/// now configured and never carries its URL or credentials.
/// </para>
/// <para>
/// A non-2xx answer or a failed request throws, so the job retries on its own policy; the HTTP client here does
/// not retry, which makes the job's attempt budget the number of POSTs an endpoint receives. A message, endpoint
/// or event configuration that is gone returns a failure: no retry can bring it back. Receivers deduplicate on
/// <c>X-Endatix-Hook-Id</c>, the outbox message id, exactly as with delivery inside the relay.
/// </para>
/// </remarks>
internal sealed class WebHookDeliveryJobHandler(
    IRepository<OutboxMessage> outboxMessages,
    WebHookEventConfigReader configReader,
    IHttpClientFactory httpClientFactory,
    ILoggerFactory loggerFactory,
    ILogger<WebHookDeliveryJobHandler> logger) : BackgroundJobHandler<WebHookDeliveryPayload>(logger)
{
    /// <summary>The HTTP client webhook jobs send with: the webhook client's settings, without its retries.</summary>
    public const string HttpClientName = "webhook-job-delivery";

    // Each attempt re-reads the outbox row, so outbox retention must allow for it: see background-processing.mdx.
    public const string MessageGone = OutboxJobFailures.MessageGone;
    public const string NotAWebHookEvent = "The outbox event is not delivered as a webhook.";
    public const string EndpointGone = "The webhook endpoint is no longer configured.";
    public const string EventDisabled = "Webhook delivery for this event is disabled.";
    public const string InvalidUrl = "The webhook endpoint URL is not valid.";
    public const string EndpointAddressNotAllowed = "The webhook endpoint address is not allowed.";

    protected override async Task<JobOutcome> ExecuteAsync(
        BackgroundJobContext job,
        WebHookDeliveryPayload payload,
        CancellationToken cancellationToken)
    {
        var message = await ReadMessageAsync(job, payload, cancellationToken);
        if (RefusalOf(message) is { } refused)
        {
            return Refused(refused);
        }

        WebHookEvents.TryGetOperation(message!.EventType, out var operation);
        using var document = JsonDocument.Parse(message.Payload);
        var formId = message.GetRequiredIdProp(document.RootElement, "formId");
        var delivery = new EndpointDelivery(message, operation, document.RootElement, payload.EndpointKey, formId);
        var endpoint = await FindEndpointAsync(job.TenantId, delivery, cancellationToken);
        return endpoint.Refusal is { } refusal
            ? Refused(refusal)
            : await SendAsync(delivery, endpoint.Endpoint!, cancellationToken);
    }

    // Scoped to the job's tenant explicitly: outside a request nothing else scopes this read. A row an earlier version
    // wrote is read as this version's event, so a job queued for it before the upgrade still delivers.
    private async Task<IOutboxMessage?> ReadMessageAsync(
        BackgroundJobContext job,
        WebHookDeliveryPayload payload,
        CancellationToken cancellationToken)
    {
        var row = await outboxMessages.FirstOrDefaultAsync(
            new OutboxMessageByIdForTenantSpec(payload.OutboxMessageId, job.TenantId),
            cancellationToken);
        return row is null ? null : LegacyOutboxEvents.Translate(new OutboxMessageView(row));
    }

    private static JobOutcome Refused(string reason) => new JobOutcome.Failed(reason);

    // Why a row can't be delivered to any endpoint: it is gone, or no webhook event.
    private static string? RefusalOf(IOutboxMessage? message) => message switch
    {
        null => MessageGone,
        _ when !WebHookEvents.TryGetOperation(message.EventType, out _) => NotAWebHookEvent,
        _ => null,
    };

    // The endpoint as it is configured now, or why the event can no longer be sent to it.
    private async Task<EndpointLookup> FindEndpointAsync(
        long tenantId,
        EndpointDelivery delivery,
        CancellationToken cancellationToken)
    {
        var eventConfig = await configReader.GetEventConfigAsync(
            new WebHookEventLookup(tenantId, delivery.Operation.EventName, delivery.FormId), cancellationToken);
        return eventConfig is { IsEnabled: true }
            ? LookUpIn(eventConfig, delivery.EndpointKey)
            : EndpointLookup.NoneBecause(EventDisabled);
    }

    private static EndpointLookup LookUpIn(WebHookEventConfig eventConfig, string endpointKey)
    {
        var endpoint = eventConfig.WebHookEndpoints?
            .FirstOrDefault(candidate => !string.IsNullOrEmpty(candidate.Url)
                && WebHookEndpointKey.Of(candidate.Url) == endpointKey);
        return endpoint switch
        {
            null => EndpointLookup.NoneBecause(EndpointGone),
            _ when !Uri.IsWellFormedUriString(endpoint.Url, UriKind.Absolute) => EndpointLookup.NoneBecause(InvalidUrl),
            _ => new EndpointLookup(endpoint, null),
        };
    }

    // One POST, through the client without retries; any answer but success is thrown for the job to retry. A refused
    // address is final, like an invalid URL: it stays refused until the configuration changes. The wrapper's message
    // names the host, so only the key and the reason are logged.
    private async Task<JobOutcome> SendAsync(
        EndpointDelivery delivery,
        WebHookEndpointConfig endpoint,
        CancellationToken cancellationToken)
    {
        try
        {
            return SucceededOrThrow(delivery, await PostAsync(delivery, endpoint, cancellationToken));
        }
        catch (HttpRequestException ex) when (OutboundAddressRefusedException.Of(ex) is { } refusal)
        {
            logger.LogWebHookEndpointRefused(
                delivery.EndpointKey, delivery.FormId, refusal.Reason, delivery.Operation.EventName, delivery.Message.Id);
            return Refused(EndpointAddressNotAllowed);
        }
    }

    private static JobOutcome SucceededOrThrow(EndpointDelivery delivery, System.Net.HttpStatusCode status) =>
        (int)status is >= 200 and <= 299
            ? JobOutcome.Success
            : throw new WebHookDeliveryFailedException(delivery.EndpointKey, status);

    private Task<System.Net.HttpStatusCode> PostAsync(
        EndpointDelivery delivery,
        WebHookEndpointConfig endpoint,
        CancellationToken cancellationToken)
    {
        var server = new WebHookServer(
            httpClientFactory.CreateClient(HttpClientName), loggerFactory.CreateLogger<WebHookServer>());
        return server.SendAsync(
            new WebHookMessage<JsonElement>(delivery.Message.Id, delivery.Operation, delivery.EventPayload),
            TaskInstructions.FromWebHookEndpointConfig(endpoint),
            cancellationToken);
    }

    /// <summary>The event a job delivers, and the key of the endpoint it delivers to.</summary>
    private sealed record EndpointDelivery(
        IOutboxMessage Message,
        WebHookOperation Operation,
        JsonElement EventPayload,
        string EndpointKey,
        long? FormId);

    /// <summary>The endpoint to send to, or why there is none.</summary>
    private sealed record EndpointLookup(WebHookEndpointConfig? Endpoint, string? Refusal)
    {
        public static EndpointLookup NoneBecause(string refusal) => new(null, refusal);
    }
}

/// <summary>
/// A webhook endpoint answered something other than success. Retryable: the endpoint may recover.
/// </summary>
/// <remarks>Names the endpoint by its key, never its URL, which may carry a secret.</remarks>
public sealed class WebHookDeliveryFailedException(string endpointKey, System.Net.HttpStatusCode status)
    : Exception($"Webhook endpoint {endpointKey} answered {(int)status}.")
{
    public string EndpointKey { get; } = endpointKey;

    public System.Net.HttpStatusCode Status { get; } = status;
}
