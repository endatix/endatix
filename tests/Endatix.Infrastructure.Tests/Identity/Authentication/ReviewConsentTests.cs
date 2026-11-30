using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Infrastructure.Identity.Authentication;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed class ReviewConsentTests : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(2000000000);
    private readonly Guid _sid = Guid.NewGuid();
    private readonly Guid _review = Guid.NewGuid();
    private const string Binding = "displayed-binding";

    [Theory]
    [InlineData("missing-key")]
    [InlineData("private-key")]
    [InlineData("missing-audience")]
    [InlineData("missing-kid")]
    public void Verify_UnconfiguredPairCannotAcceptEvenAnOtherwiseValidAssertion(string missing)
    {
        var trust = new ReviewSigningTrust("paired-api", "hub-key", _key.ExportSubjectPublicKeyInfoPem());
        trust = missing switch
        {
            "private-key" => trust with { PublicKeyPem = _key.ExportPkcs8PrivateKeyPem() },
            "missing-key" => trust with { PublicKeyPem = "" },
            "missing-kid" => trust with { KeyId = "" },
            _ => trust with { Audience = "" }
        };
        var result = new ReviewConsentVerifier(trust).Verify(Sign(Claims()), Expected(), (_now, _now.AddMinutes(5)));
        Assert.Equal(Core.Infrastructure.Result.ResultStatus.Unavailable, result.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("header.payload")]
    [InlineData("====.abc.xyz")]
    [InlineData("A.A.A")]
    [InlineData("wrong-signature")]
    [InlineData("excessive-length")]
    public void Verify_MissingMalformedOrUntrustedAssertionIsRefused(string input)
    {
        var verifier = new ReviewConsentVerifier(new("paired-api", "hub-key", _key.ExportSubjectPublicKeyInfoPem()));
        var assertion = input switch
        {
            "wrong-signature" => string.Join('.', Sign(Claims()).Split('.')[..2]) + ".AAAA",
            "excessive-length" => new string('a', 8193),
            _ => input
        };
        Assert.Equal(Core.Infrastructure.Result.ResultStatus.Forbidden, verifier.Verify(assertion, Expected(), (_now, _now.AddMinutes(5))).Status);
    }

    private ExpectedReviewConsent Expected() => new("1", "2", "3", _review, "0", Binding, "native", _sid, "bearer");

    [Theory]
    [InlineData(null, true)]
    [InlineData("loginSid", false)]
    [InlineData("loginIssuer", false)]
    [InlineData("sub", false)]
    [InlineData("tenantId", false)]
    [InlineData("binding", false)]
    [InlineData("ath", false)]
    [InlineData("aud", false)]
    [InlineData("exp", false)]
    public void Verify_RequiresConsentForTheExactDisplayedReviewAndCurrentNativeLogin(string? changed, bool accepted)
    {
        var verifier = new ReviewConsentVerifier(new("paired-api", "hub-key", _key.ExportSubjectPublicKeyInfoPem()));
        var expected = Expected();
        var claims = Claims();
        if (changed != null)
        {
            claims[changed] = changed == "exp" ? _now.ToUnixTimeSeconds() : "changed";
        }
        var result = verifier.Verify(Sign(claims), expected, (_now, _now.AddMinutes(5)));
        Assert.Equal(accepted, result.IsSuccess);
    }

    private Dictionary<string, object> Claims() => new()
    {
        ["iss"] = "endatix-hub-draft-review",
        ["aud"] = "paired-api",
        ["sub"] = "1",
        ["tenantId"] = "2",
        ["formId"] = "3",
        ["reviewId"] = _review.ToString("D"),
        ["baseVersion"] = "0",
        ["binding"] = Binding,
        ["ath"] = Base64Url.EncodeToString(SHA256.HashData("bearer"u8)),
        ["loginIssuer"] = "native",
        ["loginSid"] = _sid.ToString("D"),
        ["jti"] = Guid.NewGuid().ToString("D"),
        ["iat"] = _now.ToUnixTimeSeconds(),
        ["exp"] = _now.AddSeconds(30).ToUnixTimeSeconds()
    };

    private string Sign(Dictionary<string, object> claims)
    {
        var header = new { alg = "ES256", typ = "endatix-draft-review+jwt", kid = "hub-key" };
        var input = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(header)) + "." +
            Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signature = _key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        return input + "." + Base64Url.EncodeToString(signature);
    }

    public void Dispose() => _key.Dispose();
}
