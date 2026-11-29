using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Networking;
using Endatix.Infrastructure.Utils;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>Delivers one synthetic message through the guarded, single-attempt webhook job client.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookSampleSender(HttpClient client, IIdGenerator<long> ids, ILoggerFactory loggers)
{
    internal async Task<string> SendAsync(WebHookEventDescription sample, Func<TaskInstructions> destination, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var status = await PostAsync(sample, destination(), ct);
            return (int)status is >= 200 and <= 299 ? "delivered" : "failed";
        }
        catch (HttpRequestException ex) when (OutboundAddressRefusedException.IsCauseOf(ex))
        {
            return "refused";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Configuration and transport exceptions can include credentials or a response excerpt.
            return "failed";
        }
    }

    private Task<System.Net.HttpStatusCode> PostAsync(WebHookEventDescription sample, TaskInstructions destination, CancellationToken ct)
    {
        WebHookEvents.TryGetOperation(StringUtils.ToDottedEventType(sample.EventName), out var operation);
        var message = new WebHookMessage<JsonElement>(ids.CreateId(), operation, sample.Sample.GetProperty("payload"));
        var server = new WebHookServer(client, loggers.CreateLogger<WebHookServer>());
        return server.SendAsync(message, destination, ct);
    }
}
