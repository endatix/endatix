extern alias EndatixWebHost;

using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Endatix.IntegrationTests;

internal sealed class PairedOAuthHost : IAsyncDisposable
{
    internal const string Issuer = "https://issuer.example/";
    internal const string Resource = "https://issuer.example/api";
    internal const string Callback = "http://127.0.0.1:31415/callback";
    private const string Section = "Endatix:Auth:Providers:EndatixOAuth:";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly ECDsa _hubKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly EndatixWebApplicationFactory _source;
    private WebApplicationFactory<EndatixWebHost::Program> _host;
    internal HttpClient Browser { get; private set; }
    internal HttpClient Native { get; private set; }
    private readonly AuthenticationHeaderValue _bearer;
    internal FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    private PairedOAuthHost(EndatixWebApplicationFactory source, AuthenticationHeaderValue bearer)
    {
        _source = source;
        _bearer = bearer;
        using var signing = OAuthResourceValidationTests.Certificate(_directory, "signing");
        using var encryption = OAuthResourceValidationTests.Certificate(_directory, "encryption");
        _host = Open();
        Browser = Client();
        Native = Client();
        Native.DefaultRequestHeaders.Authorization = bearer;
    }

    internal static async Task<PairedOAuthHost> StartAsync(EndatixIntegrationWebHostFixture fixture)
    {
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var native = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        return new((EndatixWebApplicationFactory)fixture.Factory, native.DefaultRequestHeaders.Authorization!);
    }

    private WebApplicationFactory<EndatixWebHost::Program> Open() => _source.WithWebHostBuilder(b =>
    {
        b.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
        b.UseSetting(Section + "Enabled", "true");
        b.UseSetting(Section + "Issuer", Issuer);
        b.UseSetting(Section + "Resource", Resource);
        b.UseSetting(Section + "SigningCertificatePath", Path.Combine(_directory.FullName, "signing.pfx"));
        b.UseSetting(Section + "EncryptionCertificatePath", Path.Combine(_directory.FullName, "encryption.pfx"));
        b.UseSetting(Section + "Consent:ApiBase", Resource);
        b.UseSetting(Section + "Consent:HubOrigin", "https://hub.example");
        b.UseSetting(Section + "Consent:Audience", "urn:fixture:consent");
        b.UseSetting(Section + "Consent:KeyId", "hub-consent");
        b.UseSetting(Section + "Consent:PublicKeyPem", _hubKey.ExportSubjectPublicKeyInfoPem());
    });

    internal HttpClient Client() => _host.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new(Issuer),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    internal async Task RestartAsync()
    {
        Browser.Dispose();
        Native.Dispose();
        await _host.DisposeAsync();
        _host = Open();
        Browser = Client();
        Native = Client();
        Native.DefaultRequestHeaders.Authorization = _bearer;
    }

    internal async Task<HttpResponseMessage> DecideAsync(ConsentDisplay view, ConsentChoice choice)
    {
        var jwt = new JsonWebToken(_bearer.Parameter!);
        var now = Clock.GetUtcNow().ToUnixTimeSeconds();
        var header = Segment(new { alg = "ES256", typ = "endatix-oauth-consent+jwt", kid = "hub-consent" });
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
