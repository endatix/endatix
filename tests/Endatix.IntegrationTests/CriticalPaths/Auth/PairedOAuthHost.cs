extern alias EndatixWebHost;
using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Endatix.IntegrationTests;

internal sealed class PairedOAuthHost : IAsyncDisposable
{
    internal const string ISSUER = "https://issuer.example/";
    internal const string RESOURCE = "https://issuer.example/api";
    internal const string CALLBACK = "http://127.0.0.1:31415/callback";
    private const string SECTION = "Endatix:Auth:Providers:EndatixOAuth:";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly ECDsa _hubKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly EndatixWebApplicationFactory _source;
    private WebApplicationFactory<EndatixWebHost::Program> _host;
    internal HttpClient Browser { get; private set; }
    internal HttpClient Native { get; private set; }
    private readonly AuthenticationHeaderValue _bearer;
    internal FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    internal AppCommandGate Gate { get; } = new();
    internal LostCommitAcknowledgement CommitFault { get; } = new();
    internal IServiceProvider Services => _host.Services;
    internal bool ProductScopesEnabled { get; set; }

    private PairedOAuthHost(EndatixWebApplicationFactory source, AuthenticationHeaderValue bearer, bool productScopes)
    {
        _source = source;
        _bearer = bearer;
        ProductScopesEnabled = productScopes;
        using var signing = OAuthResourceValidationTests.Certificate(_directory, "signing");
        using var encryption = OAuthResourceValidationTests.Certificate(_directory, "encryption");
        _host = Open(Gate);
        Browser = Client();
        Native = Client();
        Native.DefaultRequestHeaders.Authorization = bearer;
    }

    internal static async Task<PairedOAuthHost> StartAsync(EndatixIntegrationWebHostFixture fixture, bool productScopes = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var native = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        return new((EndatixWebApplicationFactory)fixture.Factory, native.DefaultRequestHeaders.Authorization!, productScopes);
    }

    internal WebApplicationFactory<EndatixWebHost::Program> Open(AppCommandGate gate, bool paired = true) => _source.WithWebHostBuilder(b =>
    {
        b.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
        b.ConfigureTestServices(services => services.ConfigureDbContext<AppIdentityDbContext>(
            options => options.AddInterceptors(gate, CommitFault)));
        b.UseSetting(SECTION + "Enabled", "true");
        b.UseSetting(SECTION + "Issuer", ISSUER);
        b.UseSetting(SECTION + "Resource", RESOURCE);
        b.UseSetting(SECTION + "SigningCertificatePath", Path.Combine(_directory.FullName, "signing.pfx"));
        b.UseSetting(SECTION + "EncryptionCertificatePath", Path.Combine(_directory.FullName, "encryption.pfx"));
        if (!paired)
        {
            return;
        }

        b.UseSetting(SECTION + "Consent:ApiBase", RESOURCE);
        b.UseSetting(SECTION + "Consent:EnableProductScopes", ProductScopesEnabled.ToString());
        b.UseSetting(SECTION + "Consent:HubOrigin", "https://hub.example");
        b.UseSetting(SECTION + "Consent:Audience", "urn:fixture:consent");
        b.UseSetting(SECTION + "Consent:KeyId", "hub-consent");
        b.UseSetting(SECTION + "Consent:PublicKeyPem", _hubKey.ExportSubjectPublicKeyInfoPem());
    });

    internal HttpClient Client() => _host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new(ISSUER),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    internal async Task RestartAsync(bool paired = true)
    {
        Browser.Dispose();
        Native.Dispose();
        await _host.DisposeAsync();
        _host = Open(Gate, paired);
        Browser = Client();
        Native = Client();
        Native.DefaultRequestHeaders.Authorization = _bearer;
    }

    internal async Task<HttpResponseMessage> DecideAsync(ConsentDisplay view, ConsentChoice choice, string purpose = "endatix-oauth-consent+jwt")
    {
        var jwt = new JsonWebToken(_bearer.Parameter!);
        var now = Clock.GetUtcNow().ToUnixTimeSeconds();
        var header = Segment(new { alg = "ES256", typ = purpose, kid = "hub-consent" });
        var payload = Segment(new
        {
            iss = "endatix-hub-oauth-consent",
            aud = "urn:fixture:consent",
            sub = jwt.Subject,
            tenantId = jwt.GetClaim("tid").Value,
            loginIssuer = jwt.Issuer,
            loginSid = jwt.GetClaim("sid").Value,
            interactionId = view.InteractionId,
            binding = view.Binding,
            decision = choice.Decision,
            approvedScopes = choice.ApprovedScopes,
            ath = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(_bearer.Parameter!))),
            iat = now,
            exp = Math.Min(now + 60, view.ExpiresAt.ToUnixTimeSeconds()),
            jti = Guid.NewGuid()
        });
        var input = $"{header}.{payload}";
        var signature = _hubKey.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256);
        using var post = new HttpRequestMessage(HttpMethod.Post, $"api/oauth/interactions/{view.InteractionId}/decision")
        { Content = JsonContent.Create(choice) };
        post.Headers.Add("Endatix-OAuth-Consent", input + "." + Base64Url.EncodeToString(signature));
        return await Native.SendAsync(post, TestContext.Current.CancellationToken);
    }

    private static string Segment<T>(T value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));

    public async ValueTask DisposeAsync()
    {
        Browser.Dispose();
        Native.Dispose();
        await _host.DisposeAsync();
        _hubKey.Dispose();
        _directory.Delete(true);
    }
}
