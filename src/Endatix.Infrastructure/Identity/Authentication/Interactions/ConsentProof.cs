using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity.OAuth;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class ConsentProof(OAuthPairing pairing, TimeProvider clock)
{
    private static readonly JsonDocumentOptions _strictJson = new() { AllowDuplicateProperties = false, MaxDepth = 4 };

    internal VerifiedDecision? Verify(NativeConsentLogin login, OAuthInteraction row, ConsentChoice choice)
    {
        var compact = login.Assertion;
        if (CompactParts(compact) is not { } parts)
        {
            return null;
        }

        try
        {
            using var payload = VerifiedPayload(parts);
            return payload is not null && MatchesLogin(payload.RootElement, login) ? ReadDecision(payload.RootElement, row, choice) : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    private JsonDocument? VerifiedPayload(string[] parts)
    {
        if (!ValidSignature(parts))
        {
            return null;
        }

        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]), _strictJson);
        return ValidHeader(header.RootElement) ? JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]), _strictJson) : null;
    }

    private VerifiedDecision? ReadDecision(JsonElement payload, OAuthInteraction row, ConsentChoice choice) =>
        MatchesDecision(payload, row, choice) && AssertionId(payload) is { } id ? new(choice, id) : null;

    private static string[]? CompactParts(string? value)
    {
        if (value is not { Length: > 0 and <= 8192 })
        {
            return null;
        }

        var parts = value.Split('.');
        return parts.Length == 3 && parts.All(p => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ? parts : null;
    }

    private bool ValidSignature(string[] parts)
    {
        using var key = ECDsa.Create(pairing.Key);
        return key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private bool ValidHeader(JsonElement h) => h.EnumerateObject().Count() == 3 && Text(h, "alg") == "ES256"
        && Text(h, "kid") == pairing.KeyId && Text(h, "typ") == "endatix-oauth-consent+jwt";

    private bool MatchesLogin(JsonElement p, NativeConsentLogin login) =>
        Text(p, "iss") == "endatix-hub-oauth-consent" && Text(p, "aud") == pairing.Audience
        && Text(p, "sub") == login.Session.UserId.ToString(CultureInfo.InvariantCulture)
        && Text(p, "tenantId") == login.Session.TenantId.ToString(CultureInfo.InvariantCulture)
        && Text(p, "loginIssuer") == login.Session.Issuer && Text(p, "loginSid") == login.Session.Binding!.SessionId.ToString("D")
        && Text(p, "ath") == Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(login.Bearer)));

    private bool MatchesDecision(JsonElement p, OAuthInteraction row, ConsentChoice choice)
    {
        return Text(p, "interactionId") == row.Handle && Text(p, "binding") == row.Binding && choice.Binding == row.Binding
            && Text(p, "decision") == choice.Decision && p.TryGetProperty("approvedScopes", out var scopes)
            && scopes.ValueKind == JsonValueKind.Array && scopes.EnumerateArray().Select(s => s.GetString()).SequenceEqual(choice.ApprovedScopes)
            && ValidTime(p, row.ExpiresAt);
    }

    private bool ValidTime(JsonElement p, DateTime deadline)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        return Number(p, "iat") is long issued && Number(p, "exp") is long expires && issued > now - 60 && issued <= now
            && expires > now && expires <= issued + 60 && expires <= new DateTimeOffset(DateTime.SpecifyKind(deadline, DateTimeKind.Utc)).ToUnixTimeSeconds();
    }

    private static Guid? AssertionId(JsonElement p) => Text(p, "jti") is { } text && Guid.TryParseExact(text, "D", out var id)
        && id != Guid.Empty && id.ToString("D") == text ? id : null;
    private static string? Text(JsonElement p, string name) => p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static long? Number(JsonElement p, string name) => p.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;
}
