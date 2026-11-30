using System.Diagnostics;
using System.Net;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Endatix.Modules.Delivery.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class WebHookTransport(WebHookHttpClient client, LegacyWebHookHistory history, TimeProvider clock)
{
    internal async Task<SendOutcome> SendAsync(WebHookWireRequest wire, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var started = Stopwatch.GetTimestamp();
        var outcome = await PostAsync(wire, ct);
        if (wire.Receipt is { } attempt)
        {
            var duration = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var (status, state) = Receipt(outcome, wire);
            var result = new WebHookAttemptResult(now, duration, status, outcome.HttpStatus, state);
            await history.RecordAsync(attempt, result);
        }
        return outcome;
    }

    private static (string Outcome, string SigningState) Receipt(SendOutcome outcome, WebHookWireRequest wire) => outcome switch
    {
        SendOutcome.Failed { Code: "address_refused" } => ("refused", "notSent"),
        { HttpStatus: null } => ("failed", "unknown"),
        _ => (outcome is SendOutcome.Sent ? "delivered" : "failed", wire.Headers.ContainsKey(WebHookRequestHeaders.Signature) ? "signed" : "unsigned")
    };

    private async Task<SendOutcome> PostAsync(WebHookWireRequest wire, CancellationToken ct)
    {
        try
        {
            using var post = wire.CreatePost();
            using var response = await client.PostAsync(post, ct);
            return response is null ? new SendOutcome.Retry("transport_busy") :
                ForStatus(response.StatusCode) with { HttpStatus = (int)response.StatusCode };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ForFailure(ex);
        }
    }

    private static SendOutcome ForStatus(HttpStatusCode status) => status switch
    {
        >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => new SendOutcome.Sent(),
        HttpStatusCode.Gone => new SendOutcome.DeadLetter("gone_410"),
        _ => new SendOutcome.Retry("receiver_rejected")
    };

    private static SendOutcome ForFailure(Exception ex) => ex switch
    {
        HttpRequestException when OutboundAddressRefusedException.IsCauseOf(ex) =>
            new SendOutcome.Failed("address_refused", "The webhook endpoint address is not allowed."),
        FormatException or InvalidOperationException or ArgumentException =>
            new SendOutcome.Failed("invalid_request", "The webhook request configuration is invalid."),
        _ => new SendOutcome.Retry("transport_unavailable")
    };

}

internal sealed partial class LegacyWebHookHistory(IServiceScopeFactory scopes, ILogger<LegacyWebHookHistory> logger)
{
    internal async Task RecordAsync(WebHookAttempt attempt, WebHookAttemptResult result)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var history = scope.ServiceProvider.GetRequiredService<IWebHookAttemptStore>();
            await history.RecordAsync(attempt, result, CancellationToken.None);
        }
        catch (Exception)
        {
            LogReceiptFailed(logger, attempt.HookId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record legacy webhook receipt for hook {HookId}.")]
    private static partial void LogReceiptFailed(ILogger logger, long hookId);
}
