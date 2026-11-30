using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using OpenIddict.Abstractions;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed class ConsentProofTests : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly TimeProvider _clock = Substitute.For<TimeProvider>();
    private readonly OAuthPairing _pairing;
    private readonly AccessTokenSession _login = new(17, 41, null) { Issuer = "native", Binding = LoginSessionBinding.Start() };
    private readonly OAuthInteraction _row;
    private readonly ConsentChoice _choice;
    private const string BEARER = "synthetic-native-access";
    private const string SCOPE = "offline_access";

    public ConsentProofTests()
    {
        _clock.GetUtcNow().Returns(DateTimeOffset.UnixEpoch.AddYears(55));
        _pairing = new(new("https://issuer.example/"), new("https://issuer.example/api"), new()
        {
            HubOrigin = "https://hub.example",
            ApiBase = "https://issuer.example/api",
            KeyId = "hub",
            Audience = "urn:fixture:consent",
            PublicKeyPem = _key.ExportSubjectPublicKeyInfoPem()
        });
        var request = new OpenIddictRequest
        {
            ClientId = "endatix-cli",
            Scope = SCOPE,
            State = "fixture-state",
            RedirectUri = "http://127.0.0.1:31415/callback"
        };
        _row = OAuthInteraction.Browser(request, _pairing, new("fixture-cookie", _clock.GetUtcNow().UtcDateTime.AddMinutes(8)));
        _choice = new(_row.Binding, "allow", []);
    }

    [Fact]
    public void Verify_UncheckedRenewal_BindsAnIdentityOnlyApproval()
    {
        var signed = Signed();
        var verified = new ConsentProof(_pairing, _clock).Verify(new(_login, BEARER, signed), _row, _choice);
        Assert.NotNull(verified);
        _row.Decide(_login, verified, OAuthInteraction.RandomHandle());
        Assert.True(_row.RenewalRequested);
        Assert.False(_row.RenewalApproved);
        Assert.Empty(OAuthAuthorization.Principal(_row).GetScopes());
        var restored = _row.RestoreBrowserRequest();
        Assert.Equal("fixture-state", restored.State);
        Assert.Equal("endatix-cli", restored.ClientId);
        Assert.Equal("http://127.0.0.1:31415/callback", restored.RedirectUri);
        Assert.True(restored.HasScope(SCOPE));
        Assert.Equal(_choice.Binding, _row.Binding);
    }

    [Theory]
    [InlineData("ath", "different")]
    [InlineData("sub", "18")]
    [InlineData("tenantId", "42")]
    [InlineData("loginIssuer", "external")]
    [InlineData("loginSid", "another-login")]
    [InlineData("iss", "endatix-hub-draft-review")]
    [InlineData("aud", "forms-review")]
    [InlineData("decision", "deny")]
    [InlineData("interactionId", "other")]
    [InlineData("binding", "other")]
    [InlineData("approvedScopes", "offline_access")]
    [InlineData("jti", "not-a-uuid")]
    public void Verify_SignedClaimDiffersFromRequest_Refuses(string claim, string value)
    {
        var signed = Signed(payload => payload[claim] = value);
        Assert.Null(new ConsentProof(_pairing, _clock).Verify(new(_login, BEARER, signed), _row, _choice));
    }

    [Fact]
    public void Verify_ExpiredDecision_Refuses()
    {
        var signed = Signed();
        var later = _clock.GetUtcNow().AddMinutes(1);
        _clock.GetUtcNow().Returns(later);
        Assert.Null(new ConsentProof(_pairing, _clock).Verify(new(_login, BEARER, signed), _row, _choice));
    }

    private string Signed(Action<Dictionary<string, object>>? change = null)
    {
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var claims = new Dictionary<string, object>
        {
            ["iss"] = "endatix-hub-oauth-consent",
            ["aud"] = _pairing.Audience,
            ["sub"] = "17",
            ["tenantId"] = "41",
            ["loginIssuer"] = _login.Issuer!,
            ["loginSid"] = _login.Binding!.SessionId.ToString("D"),
            ["interactionId"] = _row.Handle,
            ["binding"] = _row.Binding,
            ["decision"] = "allow",
            ["approvedScopes"] = Array.Empty<string>(),
            ["ath"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(BEARER))),
            ["iat"] = now,
            ["exp"] = now + 59,
            ["jti"] = Guid.NewGuid()
        };
        change?.Invoke(claims);
        var header = Base64Url.EncodeToString("""{"typ":"endatix-oauth-consent+jwt","alg":"ES256","kid":"hub"}"""u8);
        var input = header + "." + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims));
        return input + "." + Base64Url.EncodeToString(_key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256));
    }

    public void Dispose() => _key.Dispose();
}
