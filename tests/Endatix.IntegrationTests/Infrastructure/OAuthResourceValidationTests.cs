using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Endatix.Api.Endpoints.WebHooks;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using FastEndpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Validation.AspNetCore;

namespace Endatix.IntegrationTests.Infrastructure;

[Collection(nameof(OAuthResourceHostCollection))]
public sealed partial class OAuthResourceValidationTests
{
    private static readonly Uri _issuer = new("https://issuer.example/");
    private static readonly Uri _resource = new("https://api.example/");

    [Theory]
    [InlineData("active signing")]
    [InlineData("active encryption")]
    [InlineData("verification")]
    [InlineData("retired encryption")]
    public void Non_rsa_certificate_is_rejected_during_registration(string role)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            using var ec = ECDsa.Create();
            var request = new CertificateRequest("CN=unsupported", ec, HashAlgorithmName.SHA256);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
            var path = Path.Combine(directory.FullName, "unsupported");
            File.WriteAllBytes(path, cert.Export(role == "verification" ? X509ContentType.Cert : X509ContentType.Pfx));
            var options = new OAuthIssuerOptions
            {
                SigningCertificatePath = role == "active signing" ? path : Path.Combine(directory.FullName, "signing.pfx"),
                EncryptionCertificatePath = role == "active encryption" ? path : Path.Combine(directory.FullName, "encryption.pfx"),
                VerificationCertificatePaths = role == "verification" ? [path] : [],
                RetiredEncryptionCertificatePaths = role == "retired encryption" ? [path] : []
            };
            var registration = new OAuthIssuerRegistration(_issuer, _resource);
            Assert.Throws<InvalidOperationException>(() => registration.Configure(new ServiceCollection(), options));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Discovery_advertises_only_S256_and_a_public_asymmetric_verification_key()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            await using var app = Host(directory);
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;

            // Act
            using var metadata = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration", ct));
            var discovery = metadata.RootElement;
            using var jwks = JsonDocument.Parse(await client.GetStringAsync(discovery.GetProperty("jwks_uri").GetString(), ct));

            // Assert
            Assert.Equal(_issuer.AbsoluteUri, discovery.GetProperty("issuer").GetString());
            Assert.DoesNotContain(discovery.GetProperty("scopes_supported").EnumerateArray(),
                scope => scope.GetString()!.Contains(':', StringComparison.Ordinal));
            Assert.Equal("S256", Assert.Single(discovery.GetProperty("code_challenge_methods_supported").EnumerateArray()).GetString());
            Assert.True(discovery.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
            var key = Assert.Single(jwks.RootElement.GetProperty("keys").EnumerateArray());
            Assert.Equal("RSA", key.GetProperty("kty").GetString());
            Assert.False(key.TryGetProperty("d", out _));
            Assert.Equal(new X509SecurityKey(signing).KeyId, key.GetProperty("kid").GetString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Signed_api_token_authenticates_only_on_the_current_identity_endpoint()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            await using var app = Host(directory);
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, _resource));

            // Act / Assert
            using var identity = await client.GetAsync("/api/auth/me", ct);
            Assert.Equal(HttpStatusCode.OK, identity.StatusCode);
            Assert.Equal("17", await identity.Content.ReadAsStringAsync(ct));
            using var product = await client.GetAsync("/product", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, product.StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, new Uri("https://other.example/")));
            using var otherAudience = await client.GetAsync("/api/auth/me", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, otherAudience.StatusCode);
            foreach (var invalid in new[] { AccessToken(signing, _resource, t => t.TokenType = "JWT"),
                AccessToken(signing, _resource, t => t.Issuer = "https://other.example/") })
            {
                client.DefaultRequestHeaders.Authorization = new("Bearer", invalid);
                using var refused = await client.GetAsync("/api/auth/me", ct);
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Published_verification_certificate_is_visible_before_the_signer_changes()
    {
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var current = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            using var next = Certificate(directory, "next");
            var published = Path.Combine(directory.FullName, "next.cer");
            File.WriteAllBytes(published, next.Export(X509ContentType.Cert));
            await using var app = Host(directory, new(Published: [published]));
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            using var discovery = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration", ct));
            using var keys = JsonDocument.Parse(await client.GetStringAsync(discovery.RootElement.GetProperty("jwks_uri").GetString(), ct));
            Assert.Equal(2, keys.RootElement.GetProperty("keys").GetArrayLength());
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(next, _resource));
            using var verified = await client.GetAsync("/api/auth/me", ct);
            Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paired_discovery_advertises_product_scopes_only_when_enabled(bool productScopes)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            using var hub = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pairing = new ConsentOptions
            {
                EnableProductScopes = productScopes,
                ApiBase = "https://issuer.example/api",
                HubOrigin = "https://hub.example",
                Audience = "urn:fixture:oauth",
                KeyId = "hub",
                PublicKeyPem = hub.ExportSubjectPublicKeyInfoPem()
            };
            await using var app = Host(directory, new(Consent: pairing));
            await app.StartAsync(TestContext.Current.CancellationToken);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            using var document = JsonDocument.Parse(await client.GetStringAsync("/.well-known/openid-configuration", TestContext.Current.CancellationToken));
            Assert.Equal("https://issuer.example/connect/device", document.RootElement.GetProperty("device_authorization_endpoint").GetString());
            var advertised = document.RootElement.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()).ToArray();
            Assert.All(IssuerScopes.Products, name => Assert.Equal(productScopes, advertised.Contains(name)));
            Assert.DoesNotContain("forms:write", advertised);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task An_identity_bearer_cannot_be_downgraded_to_anonymous_on_an_unmapped_operation()
    {
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            await using var app = Host(directory);
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            using var anonymous = await client.GetAsync("/public-resource", ct);
            Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, _resource));
            using var refused = await client.GetAsync("/public-resource", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("Bearer", refused.Headers.WwwAuthenticate.ToString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed record ResourceHostOptions(string[]? Published = null, ConsentOptions? Consent = null, AuthorizationData? Account = null);

    private static WebApplication Host(DirectoryInfo directory, ResourceHostOptions? options = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        builder.Services.AddAuthorization();
        if (options?.Account is { } account)
        {
            AddProductEndpoints(builder.Services, account);
        }
        builder.Services.AddDbContext<AppIdentityDbContext>(o => o.UseSqlServer());
        new OAuthIssuerRegistration(_issuer, _resource).Configure(builder.Services, new OAuthIssuerOptions
        {
            Consent = options?.Consent,
            SigningCertificatePath = Path.Combine(directory.FullName, "signing.pfx"),
            EncryptionCertificatePath = Path.Combine(directory.FullName, "encryption.pfx"),
            VerificationCertificatePaths = options?.Published ?? []
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        if (options?.Account is not null)
        {
            app.UseFastEndpoints(c =>
            {
                c.Endpoints.RoutePrefix = "api";
                c.Security.PermissionsClaimType = ClaimNames.Permission;
            });
        }
        app.MapGet("/api/auth/me", (ClaimsPrincipal user) => user.FindFirst("sub")?.Value)
            .WithMetadata(AuthSchemes.OAuthIdentityLookup).RequireAuthorization();
        app.MapGet("/product", () => "product").RequireAuthorization();
        app.MapGet("/public-resource", () => "anonymous").AllowAnonymous();
        return app;
    }

    private static void AddProductEndpoints(IServiceCollection services, AuthorizationData account)
    {
        services.AddSingleton<IClaimsTransformation>(new FixtureRights(account));
        services.AddSingleton(NSubstitute.Substitute.For<MediatR.IMediator>());
        services.AddFastEndpoints(discovery =>
        {
            discovery.DisableAutoDiscovery = true;
            discovery.Assemblies = [typeof(ListEvents).Assembly];
            discovery.Filter = type => type == typeof(ListEvents) || type == typeof(Endatix.Api.Endpoints.Submissions.ListByFormId);
        });
    }

    internal static X509Certificate2 Certificate(DirectoryInfo directory, string name)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(Path.Combine(directory.FullName, $"{name}.pfx"), certificate.Export(X509ContentType.Pfx));
        return certificate;
    }

    private static string AccessToken(X509Certificate2 certificate, Uri audience, Action<SecurityTokenDescriptor>? configure = null)
    {
        var token = new SecurityTokenDescriptor
        {
            Issuer = _issuer.AbsoluteUri,
            Audience = audience.AbsoluteUri,
            Subject = new ClaimsIdentity([new Claim("sub", "17"), new Claim("client_id", "endatix-cli")]),
            TokenType = "at+jwt",
            SigningCredentials = new X509SigningCredentials(certificate)
        };
        configure?.Invoke(token);
        return new JsonWebTokenHandler().CreateToken(token);
    }
}
