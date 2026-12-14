using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Endatix.Infrastructure.Integrations.Slack;

/// <summary>Posts one message to a Slack channel through <c>chat.postMessage</c>, without retrying.</summary>
internal sealed class SlackClient(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "endatix-slack";

    internal static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(10);

#pragma warning disable S1075 // Slack's public chat.postMessage endpoint; not environment-specific.
    private const string PostUrl = "https://slack.com/api/chat.postMessage";
#pragma warning restore S1075

    // Slack's own errors that a later attempt may not get; every other ok:false names a problem with the token,
    // the channel or the message, which no retry fixes.
    private static readonly HashSet<string> TransientErrors = new(StringComparer.Ordinal)
    {
        "ratelimited",
        "internal_error",
        "fatal_error",
        "service_unavailable",
        "request_timeout",
    };

    /// <summary>Posts <paramref name="text"/> to the target's channel and says what Slack answered.</summary>
    public async Task<SlackPostResult> PostAsync(SlackTarget target, string text, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await SendAsync(target, text, cancellationToken);
            return await ResultOfAsync(response, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            return SlackPostResult.Unreachable(exception.Message);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SlackPostResult.Unreachable($"no answer within {ApiTimeout.TotalSeconds:0} seconds");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(SlackTarget target, string text, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, PostUrl)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { channel = target.ChannelId, text }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        return await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, cancellationToken);
    }

    private static async Task<SlackPostResult> ResultOfAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            return ResultOf(response.StatusCode);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return ResultOf(body);
    }

    private static SlackPostResult ResultOf(HttpStatusCode status)
    {
        var reason = $"HTTP {(int)status}";
        return status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)status >= 500
            ? SlackPostResult.Transient(reason)
            : SlackPostResult.Rejected(reason);
    }

    // Slack answers most failures with HTTP 200 and {"ok":false,"error":"..."}. A body that is not Slack's JSON came
    // from something in between, which may answer differently next time.
    private static SlackPostResult ResultOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return ResultOf(document.RootElement);
        }
        catch (JsonException)
        {
            return SlackPostResult.Transient("response was not JSON");
        }
    }

    private static SlackPostResult ResultOf(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok)
            && ok.ValueKind == JsonValueKind.True)
        {
            return SlackPostResult.Posted;
        }

        var error = SlackError(root);
        return TransientErrors.Contains(error) ? SlackPostResult.Transient(error) : SlackPostResult.Rejected(error);
    }

    private static string SlackError(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("error", out var error)
        && error.ValueKind == JsonValueKind.String
            ? error.GetString() ?? "unknown"
            : "ok was not true";
}

/// <summary>Where a tenant's Slack notifications go.</summary>
internal sealed record SlackTarget(string HubBaseUrl, string Token, string ChannelId);

/// <summary>What Slack answered one post.</summary>
internal sealed record SlackPostResult(SlackPostOutcome Outcome, string Reason)
{
    public static SlackPostResult Posted { get; } = new(SlackPostOutcome.Posted, string.Empty);

    public static SlackPostResult Transient(string reason) => new(SlackPostOutcome.Transient, reason);

    public static SlackPostResult Rejected(string reason) => new(SlackPostOutcome.Rejected, reason);

    public static SlackPostResult Unreachable(string reason) => new(SlackPostOutcome.Unreachable, reason);
}

internal enum SlackPostOutcome
{
    /// <summary>Slack accepted the message.</summary>
    Posted,

    /// <summary>Slack answered with a failure a later attempt may not get.</summary>
    Transient,

    /// <summary>Slack did not answer at all; a later attempt may reach it.</summary>
    Unreachable,

    /// <summary>Slack refused the post for a reason only a configuration change fixes.</summary>
    Rejected,
}
