using System.Threading.RateLimiting;
using Endatix.Core.Common;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Integrations.Delivery;

// A Jobs attempt has exactly one transport call. Host-wide HttpClientFactory
// logging, cookie containers and retry handlers must not wrap it.
internal sealed class WebHookHttpClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ConcurrencyLimiter _limits;

    public WebHookHttpClient(OutboundAddressPolicy policy, IOptions<WebHookSettings> options)
    {
        var settings = options.Value.ServerSettings;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = new PublicAddressConnector(policy).ConnectAsync,
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        { Timeout = TimeSpan.FromSeconds(Math.Min(settings.AttemptTimeoutInSeconds, settings.PipelineTimeoutInSeconds)) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(WebHookRequestHeaders.Constants.ENDATIX_USER_AGENT);
        _limits = new(new() { PermitLimit = settings.MaxConcurrentRequests, QueueLimit = settings.MaxQueueSize });
    }

    internal async Task<HttpResponseMessage?> PostAsync(HttpRequestMessage post, CancellationToken ct)
    {
        using var slot = await _limits.AcquireAsync(1, ct);
        return slot.IsAcquired ? await _http.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, ct) : null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _limits.Dispose();
    }
}
