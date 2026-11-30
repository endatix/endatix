using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed record ReviewSigningTrust(string Audience, string KeyId, string PublicKeyPem);
internal sealed record ExpectedReviewConsent(string Subject, string TenantId, string FormId, Guid ReviewId,
    string BaseVersion, string Binding, string LoginIssuer, Guid LoginSid, string Bearer);

internal sealed class ReviewConsentVerifier(ReviewSigningTrust trust)
{
    private const string Issuer = "endatix-hub-draft-review";
    private const string TokenType = "endatix-draft-review+jwt";
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false, MaxDepth = 4 };

    internal Result<Guid> Verify(string assertion, ExpectedReviewConsent expected, (DateTimeOffset Now, DateTimeOffset Expiry) time)
    {
        using var key = OpenKey();
        if (key is null || string.IsNullOrWhiteSpace(trust.Audience) || string.IsNullOrWhiteSpace(trust.KeyId))
        {
            return Result.Unavailable("Review confirmation trust is unavailable.");
        }
        if (string.IsNullOrEmpty(assertion) || assertion.Length > 8192)
        {
            return Result.Forbidden();
        }
        return VerifyCompact(key, assertion, (expected, time));
    }

    private ECDsa? OpenKey()
    {
        if (!IsPublicKey(trust.PublicKeyPem))
        {
            return null;
        }
        var key = ECDsa.Create();
        if (ImportP256(key))
        {
            return key;
        }
        key.Dispose();
        return null;
    }

    private bool ImportP256(ECDsa key)
    {
        try
        {
            key.ImportFromPem(trust.PublicKeyPem);
            return key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    private static bool IsPublicKey(string text) =>
        PemEncoding.TryFind(text, out var pem) && text[pem.Label] == "PUBLIC KEY";

    private Result<Guid> VerifyCompact(ECDsa key, string assertion,
        (ExpectedReviewConsent Expected, (DateTimeOffset Now, DateTimeOffset Expiry) Time) validation)
    {
        var parts = assertion.Split('.');
        try
        {
            if (parts.Length != 3 || !parts.All(IsCompactPart) || !ValidSignature(key, parts))
            {
                return Result.Forbidden();
            }
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]), JsonOptions);
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]), JsonOptions);
            return ValidHeader(header.RootElement) ? Validate(payload.RootElement, validation.Expected, validation.Time) : Result.Forbidden();
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException)
        {
            return Result.Forbidden();
        }
    }

    private static bool IsCompactPart(string part) => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool ValidSignature(ECDsa key, string[] parts) => key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
        Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    private bool ValidHeader(JsonElement header) => header.ValueKind == JsonValueKind.Object
        && header.EnumerateObject().Count() == 3 && Text(header, "typ") == TokenType
        && Text(header, "alg") == "ES256" && Text(header, "kid") == trust.KeyId;

    private Result<Guid> Validate(JsonElement claims, ExpectedReviewConsent expected, (DateTimeOffset Now, DateTimeOffset Expiry) time)
    {
        if (claims.ValueKind != JsonValueKind.Object || Text(claims, "iss") != Issuer || Text(claims, "aud") != trust.Audience
            || !MatchesLogin(claims, expected) || !MatchesReview(claims, expected) || !ValidTime(claims, time))
        {
            return Result.Forbidden();
        }
        var text = Text(claims, "jti");
        return Guid.TryParseExact(text, "D", out var jti) && jti != Guid.Empty && jti.ToString("D") == text
            ? Result<Guid>.Success(jti) : Result.Forbidden();
    }

    private static bool MatchesLogin(JsonElement claims, ExpectedReviewConsent expected) =>
        Text(claims, "sub") == expected.Subject && Text(claims, "tenantId") == expected.TenantId
        && Text(claims, "loginIssuer") == expected.LoginIssuer && Text(claims, "loginSid") == expected.LoginSid.ToString("D")
        && Text(claims, "ath") == Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(expected.Bearer)));

    private static bool MatchesReview(JsonElement claims, ExpectedReviewConsent expected) =>
        Text(claims, "formId") == expected.FormId && Text(claims, "reviewId") == expected.ReviewId.ToString("D")
        && Text(claims, "baseVersion") == expected.BaseVersion && Text(claims, "binding") == expected.Binding;

    private static bool ValidTime(JsonElement claims, (DateTimeOffset Now, DateTimeOffset Expiry) time)
    {
        var now = time.Now.ToUnixTimeSeconds();
        return Number(claims, "iat") is long issued && Number(claims, "exp") is long expiry
            && issued > now - 60 && issued <= now && expiry > now && expiry <= issued + 60 && expiry <= time.Expiry.ToUnixTimeSeconds();
    }

    private static long? Number(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;

    private static string? Text(JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
