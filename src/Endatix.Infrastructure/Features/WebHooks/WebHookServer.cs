using System.Text;
using System.Text.Json;
using Ardalis.GuardClauses;
using Endatix.Core.Features.WebHooks;
using Endatix.Framework.Serialization;
using Endatix.Infrastructure.Networking;
using Microsoft.Extensions.Logging;
using Polly.Timeout;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Represents a server for firing WebHooks.
/// </summary>
public class WebHookServer(HttpClient httpClient, ILogger<WebHookServer> logger)
{
    internal static JsonSerializerOptions WireOptions { get; } = new() { Converters = { new LongToStringConverter() } };

    /// <summary>
    /// Fires a WebHook asynchronously.
    /// </summary>
    /// <typeparam name="T">The type of the payload carried by the WebHook message.</typeparam>
    /// <param name="message">The WebHook message to be sent.</param>
    /// <param name="instructions">Properties for the WebHook operation, including the destination URI.</param>
    /// <param name="token">A cancellation token.</param>
    /// <returns>Whether the endpoint got the webhook, failed (retryable), or was refused (final).</returns>
    internal async Task<WebHookDeliveryOutcome> FireWebHookAsync<T>(
        WebHookMessage<T> message,
        TaskInstructions instructions,
        CancellationToken token)
    {
        try
        {
            if (instructions.Uri is null || !Uri.IsWellFormedUriString(instructions.Uri, UriKind.Absolute))
            {
                logger.LogWebHookInvalidUri(message.operation, message.id);
                return WebHookDeliveryOutcome.Failed;
            }

            return await PostAsync(message, instructions, token);
        }
        // The connect-time check refused the endpoint's address. Final; the wrapper's message names the host, so it
        // is not logged.
        catch (HttpRequestException ex) when (OutboundAddressRefusedException.Of(ex) is { } refusal)
        {
            logger.LogWebHookEndpointRefused(
                WebHookEndpointKey.Of(instructions.Uri), instructions.FormId, refusal.Reason, message.operation.EventName, message.id);
            return WebHookDeliveryOutcome.Refused;
        }
        // This exception is thrown when a single request times out (configured with WebHookSettings's AttemptTimeoutInSeconds setting)
        catch (TaskCanceledException)
        {
            logger.LogWebHookTimedOut(message.operation, message.id);
        }
        // This exception is thrown when the resilience pipeline cancels any further execution (max attempts or total timeout reached.)
        catch (TimeoutRejectedException)
        {
            logger.LogWebHookRejected(message.operation, message.id);
        }
        catch (Exception)
        {
            logger.LogWebHookError(message.operation, message.id);
        }

        return WebHookDeliveryOutcome.Failed;
    }

    private async Task<WebHookDeliveryOutcome> PostAsync<T>(WebHookMessage<T> message, TaskInstructions instructions, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, instructions.Uri)
        {
            Content = CreateContent(message),
        };
        AddWebHookHeaders(request, message, instructions);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode)
        {
            logger.LogWebHookDelivered(message.operation, message.id, response.StatusCode);
            return WebHookDeliveryOutcome.Delivered;
        }

        logger.LogWebHookDeliveryFailed(message.operation, message.id, response.StatusCode);
        return WebHookDeliveryOutcome.Failed;
    }


    /// <summary>
    /// Sends the webhook once and reports the status the endpoint answered. Unlike
    /// <see cref="FireWebHookAsync{T}"/> it handles nothing: a transport failure or timeout throws, so the caller
    /// decides what a failure means.
    /// </summary>
    internal async Task<System.Net.HttpStatusCode> SendAsync<T>(
        WebHookMessage<T> message,
        TaskInstructions instructions,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, instructions.Uri)
        {
            Content = CreateContent(message),
        };
        AddWebHookHeaders(request, message, instructions);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return response.StatusCode;
    }

    private static StringContent CreateContent<T>(WebHookMessage<T> message)
    {
        var jsonContent = JsonSerializer.Serialize(message, WireOptions);
        return new StringContent(jsonContent, Encoding.UTF8, "application/json");
    }


    private static void AddWebHookHeaders<T>(HttpRequestMessage request, WebHookMessage<T> message, TaskInstructions instructions)
    {
        // Add standard Endatix webhook headers
        if (instructions.Destination is { } destination)
        {
            request.Options.Set(WebHookAttempt.Option, new(destination, message.id));
        }
        request.Headers.Add(WebHookRequestHeaders.Event, message.operation.EventName);
        request.Headers.Add(WebHookRequestHeaders.Entity, message.operation.Entity);
        request.Headers.Add(WebHookRequestHeaders.Action, message.operation.Action.GetDisplayName());
        request.Headers.Add(WebHookRequestHeaders.HookId, message.id.ToString());

        // Add authentication headers based on configuration
        AddAuthenticationHeaders(request, instructions.Authentication);
    }

    /// <summary>
    /// Adds authentication headers to the HTTP request based on the authentication configuration.
    /// </summary>
    /// <param name="request">The HTTP request message.</param>
    /// <param name="authConfig">The authentication configuration.</param>
    private static void AddAuthenticationHeaders(HttpRequestMessage request, AuthenticationConfig? authConfig)
    {
        if (authConfig == null)
        {
            return;
        }

        switch (authConfig.Type)
        {
            case AuthenticationType.ApiKey:
                Guard.Against.NullOrWhiteSpace(authConfig.ApiKeyHeader);
                Guard.Against.NullOrWhiteSpace(authConfig.ApiKey);

                request.Headers.Add(authConfig.ApiKeyHeader, authConfig.ApiKey);
                break;

            case AuthenticationType.None:
            default:
                // No authentication headers to add
                break;
        }
    }
}
