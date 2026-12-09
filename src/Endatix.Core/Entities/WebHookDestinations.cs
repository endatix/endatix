using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Core.Entities;

/// <summary>Configuration and protected signing state committed together for one destination owner.</summary>
public interface IWebHookOwner : Endatix.Core.Abstractions.ITenantOwned
{
    WebHookConfiguration WebHookSettings { get; }
    [JsonIgnore]
    WebHookSigningState WebHookSigning { get; }
    [JsonIgnore]
    Guid WebHookVersion { get; }
    void UpdateWebHookSigning(string key, string protectedSecret, DateTimeOffset now);
}

/// <summary>Destination identity is independent of event membership and list order.</summary>
public static class WebHookDestinations
{
    public static string Key(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)));

    internal static HashSet<string> Keys(WebHookConfiguration? settings) =>
        settings?.Events.Values.SelectMany(e => e?.WebHookEndpoints ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e?.Url)).Select(e => Key(e.Url)).ToHashSet() ?? [];
}

/// <summary>Protected keys and lifecycle state, stored separately from API-readable webhook configuration.</summary>
public sealed class WebHookSigningState : Dictionary<string, WebHookSigningEntry>
{
    public static WebHookSigningState Read(string json) =>
        JsonSerializer.Deserialize<WebHookSigningState>(json) ?? throw new InvalidDataException("Signing state is unavailable.");

    public WebHookSigningEntry? Find(string key) =>
        TryGetValue(key, out var value) ? value ?? throw new InvalidDataException("Signing entry is unavailable.") : null;

    public WebHookSigningEntry Require(string key, Guid version) => Find(key) ?? (version == Guid.Empty
        ? WebHookSigningEntry.Legacy : throw new InvalidDataException("Signing entry is unavailable."));

    internal WebHookSigningState Initialize(WebHookConfiguration before, Guid version)
    {
        foreach (var key in WebHookDestinations.Keys(before))
        {
            this[key] = Require(key, version);
        }
        return this;
    }

    internal string Reconcile(WebHookConfiguration? before, WebHookConfiguration? after)
    {
        var oldKeys = WebHookDestinations.Keys(before);
        var newKeys = WebHookDestinations.Keys(after);
        var removed = oldKeys.Except(newKeys).ToArray();
        var replacingSigned = removed.Any(key => Find(key)?.RequiresSigning == true);
        foreach (var key in removed)
        {
            this[key] = WebHookSigningEntry.New(Find(key)?.RequiresSigning == true);
        }
        foreach (var key in newKeys.Except(oldKeys))
        {
            this[key] = WebHookSigningEntry.New(replacingSigned || Find(key)?.RequiresSigning == true);
        }
        return JsonSerializer.Serialize(this);
    }

    internal string Enroll(string key, string protectedSecret, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedSecret);
        var prior = Find(key) ?? WebHookSigningEntry.Legacy;
        this[key] = prior with { RequiresSigning = true, Current = protectedSecret, Previous = prior.Current, PreviousUntil = now.AddHours(1) };
        return JsonSerializer.Serialize(this);
    }
}

/// <summary>Only an entry never enrolled for signing may send without a signature.</summary>
public sealed record WebHookSigningEntry([property: JsonRequired] Guid Generation, [property: JsonRequired] bool RequiresSigning,
    [property: JsonRequired] string? Current, [property: JsonRequired] string? Previous, [property: JsonRequired] DateTimeOffset PreviousUntil)
{
    /// <summary>Whether <see cref="KeysAt"/> can answer: unsigned with no keys, or signing with a current key.</summary>
    public bool IsEnrolled => (Current, RequiresSigning) switch
    {
        (null, false) => Previous is null,
        ({ Length: > 0 }, true) => true,
        _ => false
    };

    public IReadOnlyList<string> KeysAt(DateTimeOffset now) => (Current, RequiresSigning) switch
    {
        (null, false) when Previous is null => [],
        ({ Length: > 0 } current, true) when Previous is { Length: > 0 } previous && now < PreviousUntil => [current, previous],
        ({ Length: > 0 } current, true) => [current],
        _ => throw new InvalidDataException("This destination requires signing key enrollment.")
    };
    public static WebHookSigningEntry Legacy { get; } = new(Guid.Empty, false, null, null, default);
    internal static WebHookSigningEntry New(bool requiresSigning) => Legacy with { Generation = Guid.NewGuid(), RequiresSigning = requiresSigning };
}
