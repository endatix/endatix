using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed record WebHookWireRequest(string Url, string Body, Dictionary<string, string> Headers,
    WebHookAttempt? Receipt) : PreparedRequest
{
    public override string ToString() => nameof(WebHookWireRequest);

    internal HttpRequestMessage CreatePost()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in Headers)
        {
            request.Headers.Add(name, value);
        }
        return request;
    }
}

internal sealed class WebHookWireHeaders(MessageInput message, DateTimeOffset now)
{
    private readonly string _timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    internal Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> Diagnostics { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal void Configure(WebHookOperation operation, IReadOnlyDictionary<string, string> custom)
    {
        Values.Add(WebHookRequestHeaders.Event, operation.EventName);
        Values.Add(WebHookRequestHeaders.Entity, operation.Entity);
        Values.Add(WebHookRequestHeaders.Action, operation.Action.GetDisplayName());
        Values.Add(WebHookRequestHeaders.HookId, message.EventKey.StartsWith("test:", StringComparison.Ordinal)
            ? message.EventKey[5..] : message.EventKey);
        foreach (var (name, value) in custom)
        {
            Add(name, value);
            Diagnostics.Add(name, "[masked]");
        }
    }

    internal void Standard(IReadOnlyList<string> secrets)
    {
        var data = Encoding.UTF8.GetBytes($"{message.EventKey}.{_timestamp}.{message.Content}");
        Add("webhook-id", message.EventKey);
        Add("webhook-timestamp", _timestamp);
        Add("webhook-signature", string.Join(' ', secrets.Select(secret => StandardValue(secret, data))));
        Diagnostics.Add("webhook-id", message.EventKey);
        Diagnostics.Add("webhook-timestamp", _timestamp);
        Diagnostics.Add("webhook-signature", "[masked]");
    }

    internal void Legacy(byte[][] keys)
    {
        if (keys.Length == 0)
        {
            return;
        }
        var data = Encoding.UTF8.GetBytes($"{_timestamp}.{message.Content}");
        Add(WebHookRequestHeaders.Timestamp, _timestamp);
        Add(WebHookRequestHeaders.Signature, string.Join(", ", keys.Select(key =>
            "v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(key, data)))));
    }

    private void Add(string name, string value)
    {
        if (!Values.TryAdd(name, value))
        {
            throw new WebHookHeaderCollisionException();
        }
    }

    private static string StandardValue(string secret, byte[] data)
    {
        if (!secret.StartsWith("whsec_", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Webhook signing key is unavailable.");
        }
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), data));
    }
}

/// <summary>A stored custom header has the name of a header the webhook request sets itself.</summary>
public sealed class WebHookHeaderCollisionException() : Exception("A custom webhook header collides with a built-in header.");
