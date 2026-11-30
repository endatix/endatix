using System.Collections.Frozen;
using System.Text.Json;

namespace Endatix.Modules.Integrations;

internal sealed class EndpointHeaders(ISecretProtector secrets)
{
    private const string COLUMN = "CustomHeadersCiphertext";
    private static readonly FrozenSet<string> _signingHeaders =
        new[] { "webhook-id", "webhook-timestamp", "webhook-signature" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string? ReservedHeaderError(IEnumerable<string> names) =>
        names.FirstOrDefault(_signingHeaders.Contains) is { } name
            ? $"Rename the custom header '{name}' on the destination and its receiver. This name is reserved for webhook signing."
            : null;

    public string Protect(long tenantId, Dictionary<string, Dictionary<string, string>> byEvent) =>
        secrets.Protect(tenantId, COLUMN, JsonSerializer.Serialize(byEvent));

    public bool HasCredentials(long tenantId, string? ciphertext) =>
        ciphertext is not null && Read(tenantId, ciphertext).Values.Any(fields => fields.Count != 0);

    public bool Matches(long tenantId, string? ciphertext, Dictionary<string, Dictionary<string, string>> expected)
    {
        if (ciphertext is null)
        {
            return expected.Values.All(fields => fields.Count == 0);
        }

        var actual = Read(tenantId, ciphertext);
        return actual.Count == expected.Count && expected.All(entry =>
            actual.TryGetValue(entry.Key, out var fields) && fields.Count == entry.Value.Count &&
            entry.Value.All(pair => fields.TryGetValue(pair.Key, out var value) && value == pair.Value));
    }

    public IReadOnlyDictionary<string, string> ForEvent(long tenantId, string? ciphertext, string eventName)
    {
        if (ciphertext is null)
        {
            return FrozenDictionary<string, string>.Empty;
        }

        var byEvent = Read(tenantId, ciphertext);
        return byEvent.TryGetValue(eventName, out var headers) ? headers : FrozenDictionary<string, string>.Empty;
    }

    private Dictionary<string, Dictionary<string, string>> Read(long tenantId, string ciphertext)
    {
        var plaintext = secrets.Unprotect(tenantId, COLUMN, ciphertext);
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(plaintext)
            ?? throw new InvalidDataException("Webhook destination headers are unavailable.");
    }
}
