using System.Net.Http.Json;
using System.Text.Json;

namespace Endatix.Messaging.RabbitMQ;

internal sealed class QueuePolicyCheck(HttpClient management, string virtualHost)
{
    internal async Task VerifyAsync(Subscription subscription, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var queue = Uri.EscapeDataString(subscription.Queue);
        // Without disable_stats policy fields can come from asynchronously sampled statistics.
        var path = $"queues/{Uri.EscapeDataString(virtualHost)}/{queue}?disable_stats=true";
        var result = await management.GetFromJsonAsync<JsonElement>(path, deadline.Token);
        if (result.GetProperty("name").GetString() != subscription.Queue ||
            result.GetProperty("vhost").GetString() != virtualHost ||
            result.GetProperty("type").GetString() != "quorum" ||
            EffectiveOverflow(result) != "reject-publish")
        {
            throw new InvalidOperationException($"Cannot verify reject-publish overflow for quorum queue '{subscription.Queue}'.");
        }
    }

    private static string? EffectiveOverflow(JsonElement queue)
    {
        var policies = queue.GetProperty("effective_policy_definition");
        return policies.TryGetProperty("overflow", out var overflow) ? overflow.GetString() :
            queue.GetProperty("arguments").GetProperty("x-overflow").GetString();
    }
}
