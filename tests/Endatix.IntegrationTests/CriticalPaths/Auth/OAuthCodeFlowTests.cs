using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.Abstractions;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
public sealed partial class OAuthCodeFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string ISSUER = "https://issuer.example/";
    private const string RESOURCE = "https://api.example/";
    private const string REDIRECT = "http://127.0.0.1:31415/callback";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Native_identity_lookup_still_requires_the_hosts_final_default_policy()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Ct);
        using var native = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        using var original = await native.GetAsync("/api/auth/me", Ct);
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);

        var factory = (EndatixWebApplicationFactory)fixture.Factory;
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.PostConfigure<AuthorizationOptions>(options => options.DefaultPolicy =
                new AuthorizationPolicyBuilder(options.DefaultPolicy).RequireClaim("additional_host_requirement").Build())));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = native.DefaultRequestHeaders.Authorization;
        using var denied = await client.GetAsync("/api/auth/me", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Restart_with_rotated_keys_redeems_outstanding_code_without_enabling_browser_approval()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        var tenant = world.Tenants[0];
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var oldSigning = OAuthResourceValidationTests.Certificate(directory, "signing");
            using var oldEncryption = OAuthResourceValidationTests.Certificate(directory, "encryption");
            using var newSigning = OAuthResourceValidationTests.Certificate(directory, "next");
            using var newEncryption = OAuthResourceValidationTests.Certificate(directory, "next-encryption");
            var certPath = Path.Combine(directory.FullName, "previous.cer");
            File.WriteAllBytes(certPath, oldSigning.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert));
            var factory = (EndatixWebApplicationFactory)fixture.Factory;
            AuthorizationCode grant;
            Pair previous;
            await using (var first = factory.WithWebHostBuilder(builder =>
            {
                ConfigureApprovedIssuer(builder, directory, tenant.Admin);
            }))
            {
                using var client = first.CreateClient(ClientOptions());
                grant = await AuthorizeAsync(client);
                previous = await LoginAsync(client);
            }
            await using var second = factory.WithWebHostBuilder(builder => ConfigureRotatedIssuer(builder, directory, certPath));
            using var restarted = second.CreateClient(ClientOptions());
            AssertSignedBy(await ExchangeAsync(restarted, grant), newSigning.Thumbprint);
            await AssertIdentityOnlyAsync(restarted, previous, tenant.Admin);
            AssertSignedBy(await RefreshAsync(restarted, previous.Refresh), newSigning.Thumbprint);
            Assert.Equal("access_denied", (await AuthorizationResponseAsync(restarted, Pkce())).Error);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private const string SECTION = "Endatix:Auth:Providers:EndatixOAuth:";
    private void ConfigureRotatedIssuer(IWebHostBuilder builder, DirectoryInfo directory, string previousSigning)
    {
        ConfigureIssuer(builder, directory);
        builder.UseSetting(SECTION + "SigningCertificatePath", Path.Combine(directory.FullName, "next.pfx"));
        builder.UseSetting(SECTION + "EncryptionCertificatePath", Path.Combine(directory.FullName, "next-encryption.pfx"));
        builder.UseSetting(SECTION + "VerificationCertificatePaths:0", previousSigning);
        builder.UseSetting(SECTION + "RetiredEncryptionCertificatePaths:0", Path.Combine(directory.FullName, "encryption.pfx"));
    }

    private static void AssertSignedBy(Reply issued, string thumbprint)
    {
        Assert.True(issued.Status == HttpStatusCode.OK, ProtocolError(issued));
        Assert.Equal(thumbprint, new JsonWebToken(Token(issued.Body, "access_token")).Kid);
    }

    private static WebApplicationFactoryClientOptions ClientOptions() => new() { BaseAddress = new(ISSUER), AllowAutoRedirect = false };

    [Fact]
    public async Task Cli_grant_calls_me_rotates_once_and_revokes_only_its_session()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        var tenant = world.Tenants[0];
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var signing = OAuthResourceValidationTests.Certificate(directory, "signing");
            using var encryption = OAuthResourceValidationTests.Certificate(directory, "encryption");
            var factory = (EndatixWebApplicationFactory)fixture.Factory;
            var fault = new LostCommitAcknowledgement();
            await using var host = factory.WithWebHostBuilder(builder =>
            {
                ConfigureApprovedIssuer(builder, directory, tenant.Admin);
                builder.ConfigureTestServices(services => services.ConfigureDbContext<AppIdentityDbContext>(o => o.AddInterceptors(fault)));
            });
            using var client = host.CreateClient(ClientOptions());
            var pair = await LoginAsync(client);
            var independent = await LoginAsync(client);
            await AssertSingleUseCodeAsync(client);
            await AssertIdentityOnlyAsync(client, pair, tenant.Admin);
            if (Environment.GetEnvironmentVariable("ENDATIX_TEST_BUILT_CLI") == "true")
            {
                await OAuthCliConsumer.CheckAsync(client, pair.Access, tenant.Admin);
            }
            await AssertSingleRenewalAndRevocationAsync(client, pair.Refresh);
            Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(client, independent.Refresh)).Status);
            await AssertConcurrentRevocationAsync(client);
            await AssertAmbiguousExchangeAsync(client, fault);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static async Task AssertSingleUseCodeAsync(HttpClient client)
    {
        var grant = await AuthorizeAsync(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeAsync(client, grant, REDIRECT + "/other")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeAsync(client, grant with { Verifier = new string('z', 43) })).Status);
        Assert.Equal(HttpStatusCode.OK, (await ExchangeAsync(client, grant)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeAsync(client, grant)).Status);
    }

    private static async Task AssertAmbiguousExchangeAsync(HttpClient client, LostCommitAcknowledgement fault)
    {
        var grant = await AuthorizeAsync(client);
        fault.Armed = true;
        var ambiguous = await ExchangeAsync(client, grant);
        Assert.False(fault.Armed);
        Assert.Equal(HttpStatusCode.InternalServerError, ambiguous.Status);
        Assert.False(ambiguous.Body.TryGetProperty("access_token", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await ExchangeAsync(client, grant)).Status);
    }

    private static async Task AssertSingleRenewalAndRevocationAsync(HttpClient client, string refresh)
    {
        var attempts = await Task.WhenAll(RefreshAsync(client, refresh), RefreshAsync(client, refresh));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.BadRequest], attempts.Select(x => x.Status).Order().ToArray());
        var winner = attempts.Single(x => x.Status == HttpStatusCode.OK);
        var successor = await RefreshAsync(client, Token(winner.Body, "refresh_token"));
        Assert.Equal(HttpStatusCode.OK, successor.Status);
        var latest = Token(successor.Body, "refresh_token");
        await RevokeAsync(client, latest);
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(client, latest)).Status);
    }

    private void ConfigureApprovedIssuer(IWebHostBuilder builder, DirectoryInfo directory, SeededUser user)
    {
        ConfigureIssuer(builder, directory);
        builder.ConfigureTestServices(services => InstallTestConsent(services, new(user.Id, user.TenantId)));
    }

    private static async Task AssertConcurrentRevocationAsync(HttpClient client)
    {
        var pair = await LoginAsync(client);
        var refresh = RefreshAsync(client, pair.Refresh);
        var revoke = RevokeAsync(client, pair.Refresh);
        await Task.WhenAll(refresh, revoke);
        var rotated = await refresh;
        Assert.True(rotated.Status is HttpStatusCode.OK or HttpStatusCode.BadRequest, ProtocolError(rotated));
        var latest = rotated.Status == HttpStatusCode.OK ? Token(rotated.Body, "refresh_token") : pair.Refresh;
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(client, latest)).Status);
    }

    private void ConfigureIssuer(IWebHostBuilder builder, DirectoryInfo directory)
    {
        builder.ConfigureTestServices(services => services.ConfigureDbContext<AppIdentityDbContext>(options =>
        {
            if (fixture.Provider == TestDatabaseProvider.PostgreSql)
            {
                options.UseNpgsql(fixture.Database.ConnectionString, pg => pg.EnableRetryOnFailure());
            }
            else
            {
                options.UseSqlServer(fixture.Database.ConnectionString, sql => sql.EnableRetryOnFailure());
            }
        }));
        builder.UseSetting(SECTION + "Enabled", "true");
        builder.UseSetting(SECTION + "Issuer", ISSUER);
        builder.UseSetting(SECTION + "Resource", RESOURCE);
        builder.UseSetting(SECTION + "SigningCertificatePath", Path.Combine(directory.FullName, "signing.pfx"));
        builder.UseSetting(SECTION + "EncryptionCertificatePath", Path.Combine(directory.FullName, "encryption.pfx"));
    }

    private static async Task<Pair> LoginAsync(HttpClient client)
    {
        var grant = await AuthorizeAsync(client);
        var exchanged = await ExchangeAsync(client, grant);
        Assert.True(exchanged.Status == HttpStatusCode.OK, ProtocolError(exchanged));
        return new(Token(exchanged.Body, "access_token"), Token(exchanged.Body, "refresh_token"));
    }

    private sealed record AuthorizationCode(string Code, string Verifier);

    private static async Task<AuthorizationCode> AuthorizeAsync(HttpClient client)
    {
        var verifier = Pkce();
        var result = await AuthorizationResponseAsync(client, verifier);
        Assert.True(result.Error is null, $"Authorization failed: {result.Diagnostic}");
        return new(result.Code!, verifier);
    }

    private static string Pkce() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static async Task<AuthorizationReply> AuthorizationResponseAsync(HttpClient client, string verifier)
    {
        var state = Guid.NewGuid().ToString("N");
        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = "endatix-cli",
            ["response_type"] = "code",
            ["scope"] = "offline_access",
            ["redirect_uri"] = REDIRECT,
            ["resource"] = RESOURCE,
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        using var authorize = await client.GetAsync(QueryHelpers.AddQueryString("connect/authorize", parameters), Ct);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var redirect = authorize.Headers.Location!;
        Assert.Equal(REDIRECT, redirect.GetLeftPart(UriPartial.Path));
        var result = QueryHelpers.ParseQuery(redirect.Query);
        Assert.Equal(state, result["state"].ToString());
        Assert.Equal(ISSUER, result["iss"].ToString());
        return AuthorizationReply.Parse(result);
    }

    private static async Task AssertIdentityOnlyAsync(HttpClient client, Pair pair, SeededUser user)
    {
        using var me = new HttpRequestMessage(HttpMethod.Get, "api/auth/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pair.Access);
        using var result = await client.SendAsync(me, Ct);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(user.Id.ToString(), body.GetProperty("userId").ToString());
        Assert.Equal(user.TenantId.ToString(), body.GetProperty("tenantId").ToString());
        using var forms = new HttpRequestMessage(HttpMethod.Get, "api/forms");
        forms.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pair.Access);
        using var refused = await client.SendAsync(forms, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    private static Task<Reply> ExchangeAsync(HttpClient client, AuthorizationCode grant, string redirect = REDIRECT) =>
        PostAsync(client, "connect/token", new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = grant.Code,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = grant.Verifier
        });

    private static Task<Reply> RefreshAsync(HttpClient client, string credential) =>
        PostAsync(client, "connect/token", new() { ["grant_type"] = "refresh_token", ["refresh_token"] = credential });

    private static async Task RevokeAsync(HttpClient client, string credential)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        { ["client_id"] = "endatix-cli", ["token_type_hint"] = "refresh_token", ["token"] = credential });
        using var response = await client.PostAsync("connect/revoke", content, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<Reply> PostAsync(HttpClient client, string path, Dictionary<string, string> fields)
    {
        fields["client_id"] = "endatix-cli";
        using var content = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync(path, content, Ct);
        return new(response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private static string Token(JsonElement body, string field) => body.GetProperty(field).GetString()!;
    private static string ProtocolError(Reply reply) => reply.Body.TryGetProperty("error", out var error)
        && error.GetString() is "invalid_grant" or "invalid_request" or "invalid_client" or "invalid_target"
        ? $"{reply.Status}: {error.GetString()}" : reply.Status.ToString();
    private sealed record Pair(string Access, string Refresh);
    private sealed record Reply(HttpStatusCode Status, JsonElement Body);
    private static void InstallTestConsent(IServiceCollection services, ApprovedHomeLogin account)
    {
        services.AddOpenIddict().AddServer(server =>
        {
            server.RemoveEventHandler(OAuthAuthorization.Unpaired);
            server.AddEventHandler<OpenIddict.Server.OpenIddictServerEvents.HandleAuthorizationRequestContext>(b => b.UseInlineHandler(context =>
            {
                context.SignIn(OAuthAuthorization.Principal(account, context.Request.GetResources().Single(), context.Request.HasScope("offline_access")));
                return default;
            }));
        });
    }
}
