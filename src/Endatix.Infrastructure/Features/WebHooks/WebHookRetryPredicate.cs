using System.Collections.Immutable;
using System.Net.Sockets;
using Endatix.Infrastructure.Networking;
using Polly.Retry;
using Polly.Timeout;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Which outcomes the typed <see cref="WebHookServer"/> client behind <c>IWebHookService.EnqueueWebHookAsync</c>
/// retries. Webhook jobs use a client without retries.
/// </summary>
internal static class WebHookRetryPredicate
{
    private static readonly ImmutableArray<Type> ExceptionsToHandle =
    [
        typeof(TimeoutRejectedException),
        typeof(SocketException),
        typeof(HttpRequestException),
    ];

    /// <summary>A refused endpoint address is never retried: the answer cannot change while the configuration stays.</summary>
    public static ValueTask<bool> ShouldRetry(RetryPredicateArguments<HttpResponseMessage> ex) =>
        new(!OutboundAddressRefusedException.IsCauseOf(ex.Outcome.Exception)
            && (ExceptionsToHandle.Contains(ex.GetType()) || ex.Outcome.Result?.IsSuccessStatusCode == false));
}
