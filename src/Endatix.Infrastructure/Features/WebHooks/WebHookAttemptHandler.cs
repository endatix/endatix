using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.WebHooks;

internal sealed record WebHookDestination(WebHookEventLookup Lookup, long? OwnerFormId, string Key, Guid Generation);
internal sealed record WebHookAttempt(WebHookDestination Destination, long HookId)
{
    internal static readonly HttpRequestOptionsKey<WebHookAttempt> Option = new("Endatix.WebHookAttempt");
}

internal sealed record WebHookAttemptResult(DateTimeOffset Started, long Milliseconds, string Outcome, int? StatusCode, string SigningState);

internal interface IWebHookAttemptStore
{
    Task<byte[][]> KeysAsync(WebHookAttempt attempt, DateTimeOffset now, CancellationToken ct);
    Task RecordAsync(WebHookAttempt attempt, WebHookAttemptResult result, CancellationToken ct);
}

// Inside the retry handler: each actual POST gets fresh keys, timestamp and attempt metadata.
internal sealed class WebHookAttemptHandler(IServiceScopeFactory scopes, TimeProvider clock, ILogger<WebHookAttemptHandler> logger)
    : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.Options.TryGetValue(WebHookAttempt.Option, out var attempt))
        {
            throw new InvalidOperationException("Webhook destination identity is missing.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWebHookAttemptStore>();
        var now = clock.GetUtcNow();
        var keys = await store.KeysAsync(attempt, now, cancellationToken);
        var signatures = new Signatures(keys, now);
        await signatures.ApplyAsync(request, cancellationToken);
        var receipt = new Receipt(store, attempt, now);
        return await DeliverAsync(request, receipt, cancellationToken);
    }

    private async Task<HttpResponseMessage> DeliverAsync(HttpRequestMessage request, Receipt receipt, CancellationToken ct)
    {
        var signingState = request.Headers.Contains(WebHookRequestHeaders.Signature) ? "signed" : "unsigned";
        try
        {
            var response = await base.SendAsync(request, ct);
            receipt.Answered(response, signingState);
            return response;
        }
        catch (HttpRequestException e) when (OutboundAddressRefusedException.IsCauseOf(e))
        {
            receipt.Refused();
            throw;
        }
        finally
        {
            await receipt.SaveAsync(logger);
        }
    }

    private sealed class Receipt(IWebHookAttemptStore store, WebHookAttempt attempt, DateTimeOffset now)
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private string _outcome = "failed";
        private int? _status;
        private string _signingState = "unknown";

        internal void Answered(HttpResponseMessage response, string signingState)
        {
            _status = (int)response.StatusCode;
            _outcome = response.IsSuccessStatusCode ? "delivered" : "failed";
            _signingState = signingState;
        }

        internal void Refused()
        {
            _outcome = "refused";
            _signingState = "notSent";
        }

        internal async Task SaveAsync(ILogger logger)
        {
            var result = new WebHookAttemptResult(now, (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds, _outcome, _status, _signingState);
            try
            {
                await store.RecordAsync(attempt, result, CancellationToken.None);
                return;
            }
            catch (Exception)
            {
                // A history write cannot turn a successful POST into a retry and duplicate delivery.
            }
            logger.LogWarning("Could not record webhook attempt for hook {HookId}.", attempt.HookId);
        }
    }

    private sealed class Signatures(byte[][] keys, DateTimeOffset now)
    {
        internal async Task ApplyAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Remove(WebHookRequestHeaders.Signature);
            request.Headers.Remove(WebHookRequestHeaders.Timestamp);
            if (keys.Length == 0)
            {
                return;
            }

            var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            var prefix = Encoding.ASCII.GetBytes(timestamp + ".");
            request.Headers.Add(WebHookRequestHeaders.Timestamp, timestamp);
            foreach (var key in keys)
            {
                request.Headers.Add(WebHookRequestHeaders.Signature, Compute(key, prefix, body));
            }
        }

        private static string Compute(byte[] key, byte[] prefix, byte[] body)
        {
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            mac.AppendData(prefix);
            mac.AppendData(body);
            return "v1=" + Convert.ToHexStringLower(mac.GetHashAndReset());
        }
    }
}
