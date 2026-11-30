using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Core.Entities;

namespace Endatix.Modules.Integrations;

internal sealed class WebHookEndpoint(long tenantId, long? formId, string url)
{
    public long Id { get; set; }
    public long TenantId { get; private set; } = tenantId;
    public long? FormId { get; private set; } = formId;
    public string Url { get; private set; } = url;
    public string? Name { get; private set; }
    public string EventTypesJson { get; private set; } = "[]";
    public string? CustomHeadersCiphertext { get; private set; }
    public string Source { get; private set; } = "user";
    public Guid? LegacyGeneration { get; private set; }
    public string? OwnerClientId { get; private set; }
    public byte[]? UrlDigest { get; private set; }
    public bool IsEnabled { get; private set; } = true;
    public DateTimeOffset? DisabledAt { get; private set; }
    public string? DisabledReason { get; private set; }
    public DateTimeOffset? FirstFailureAt { get; private set; }
    public DateTimeOffset? LastSuccessAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public long? CreatedByUserId { get; private set; }
    public DateTimeOffset? ModifiedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }
    public long Version { get; private set; }
    public string SigningSecretCiphertext { get; private set; } = string.Empty;
    public string SigningSecretHint { get; private set; } = string.Empty;
    public string? PreviousSigningSecretCiphertext { get; private set; }
    public DateTimeOffset? PreviousSecretExpiresAt { get; private set; }

    public void AssignClient(string source, string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(clientId.Length, 100);
        OwnerClientId = clientId;
        Source = source;
        SetUrl(Url);
    }

    public void SetUrl(string value)
    {
        if (LegacyGeneration.HasValue && !string.Equals(value, Url, StringComparison.Ordinal))
        {
            LegacyGeneration = Guid.NewGuid();
        }
        Url = value;
        UrlDigest = OwnerClientId is null ? null : Convert.FromHexString(WebHookDestinations.Key(value));
    }

    internal bool SubscribesTo(string? eventName) => IsEnabled && DeletedAt is null && IncludesEvent(EventTypesJson, eventName);

    internal (string Url, string Events, string? Headers, bool Enabled, DateTimeOffset? DeletedAt) Projection() =>
        (Url, EventTypesJson, CustomHeadersCiphertext, IsEnabled, DeletedAt);

    internal static bool IncludesEvent(string events, string? eventName) =>
        JsonSerializer.Deserialize<string[]>(events)!.Contains(eventName, StringComparer.Ordinal);

    public bool MatchesSubscription(long tenant, string client, string exactUrl) =>
        DeletedAt is null && TenantId == tenant
        && string.Equals(OwnerClientId, client, StringComparison.Ordinal)
        && string.Equals(Url, exactUrl, StringComparison.Ordinal);

    public void Configure(string? name, IEnumerable<string> events, string? encryptedHeaders)
    {
        Name = name;
        EventTypesJson = JsonSerializer.Serialize(events.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        CustomHeadersCiphertext = encryptedHeaders;
    }

    public void Initialize(long? userId, DateTimeOffset now)
    {
        CreatedAt = now;
        CreatedByUserId = userId;
        Version = 1;
    }

    public void MarkMigrated(Guid generation)
    {
        Source = "migrated";
        LegacyGeneration = generation;
    }

    public void Modified(DateTimeOffset now)
    {
        ModifiedAt = now;
        Version++;
    }

    public void Delete(DateTimeOffset now)
    {
        DeletedAt = now;
    }

    public void Enable()
    {
        IsEnabled = true;
        DisabledAt = null;
        DisabledReason = null;
        FirstFailureAt = null;
    }

    public void Disable(DateTimeOffset now, string reason)
    {
        IsEnabled = false;
        DisabledAt = now;
        DisabledReason = reason;
    }

    public void RecordFailure(DateTimeOffset now, bool gone)
    {
        FirstFailureAt ??= now;
        if (gone || now - FirstFailureAt >= TimeSpan.FromDays(5))
        {
            Disable(now, gone ? "gone_410" : "failing_5_days");
        }
    }

    public void RecordSuccess(DateTimeOffset now)
    {
        FirstFailureAt = null;
        LastSuccessAt = now;
    }

    public string IssueSecret(ISecretProtector secrets, DateTimeOffset now)
    {
        var issued = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var ciphertext = secrets.Protect(TenantId, nameof(SigningSecretCiphertext), issued);
        if (SigningSecretCiphertext.Length != 0)
        {
            var previous = secrets.Unprotect(TenantId, nameof(SigningSecretCiphertext), SigningSecretCiphertext);
            PreviousSigningSecretCiphertext = secrets.Protect(TenantId, nameof(PreviousSigningSecretCiphertext), previous);
            PreviousSecretExpiresAt = now.AddHours(24);
        }
        SigningSecretCiphertext = ciphertext;
        SigningSecretHint = issued[^5..];
        return issued;
    }

    public IReadOnlyList<string> SigningSecrets(ISecretProtector secrets, DateTimeOffset now)
    {
        var current = secrets.Unprotect(TenantId, nameof(SigningSecretCiphertext), SigningSecretCiphertext);
        if (PreviousSigningSecretCiphertext is null || !(now < PreviousSecretExpiresAt))
        {
            return [current];
        }
        return [current, secrets.Unprotect(TenantId, nameof(PreviousSigningSecretCiphertext), PreviousSigningSecretCiphertext)];
    }
}
