using System.Net;
using System.Security.Claims;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.TestHost;

namespace Endatix.IntegrationTests.Infrastructure;

[CollectionDefinition(nameof(OAuthResourceHostCollection), DisableParallelization = true)]
public sealed class OAuthResourceHostCollection;

public sealed partial class OAuthResourceValidationTests
{
    [Theory]
    [InlineData("webhooks:read", "access.apps.api access.apps.hub", HttpStatusCode.OK)]
    [InlineData("webhooks:test", "access.apps.api access.apps.hub", HttpStatusCode.Forbidden)]
    [InlineData("webhooks:manage", "access.apps.api access.apps.hub", HttpStatusCode.Forbidden)]
    [InlineData("offline_access", "Admin", HttpStatusCode.Forbidden)]
    [InlineData("webhooks:read", "access.apps.hub", HttpStatusCode.Forbidden)]
    [InlineData("webhooks:read", "access.apps.api", HttpStatusCode.Forbidden)]
    [InlineData("webhooks:read  forms:read", "Admin", HttpStatusCode.Forbidden)]
    [InlineData("webhooks:read webhooks:read", "Admin", HttpStatusCode.Forbidden)]
    [InlineData("read:forms", "Admin", HttpStatusCode.Forbidden)]
    public async Task Catalogue_access_requires_read_consent_api_entry_and_hub_permission(
        string grant, string permissions, HttpStatusCode expected)
    {
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            var account = permissions == "Admin"
                ? AuthorizationData.ForAuthenticatedUser("17", 42, ["Admin"], [])
                : AuthorizationData.ForAuthenticatedUser("17", 42, [], permissions.Split(' '));
            await using var app = Host(directory, new(Account: account));
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, _resource,
                t => t.Claims = new Dictionary<string, object> { ["scope"] = grant, ["tid"] = "42" }));
            using var response = await client.GetAsync("/webhooks/events", ct);
            Assert.Equal(expected, response.StatusCode);
            if (grant != "webhooks:read")
            {
                Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"webhooks:read\"", response.Headers.WwwAuthenticate.ToString());
            }
            else if (expected == HttpStatusCode.Forbidden)
            {
                Assert.DoesNotContain("insufficient_scope", response.Headers.WwwAuthenticate.ToString());
            }
            if (expected == HttpStatusCode.OK)
            {
                Assert.Contains("items", await response.Content.ReadAsStringAsync(ct));
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class FixtureRights(AuthorizationData account) : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            if (!principal.Identities.OfType<AuthorizedIdentity>().Any())
            {
                principal.AddIdentity(new AuthorizedIdentity(account));
            }

            return Task.FromResult(principal);
        }
    }

    [Fact]
    public async Task Only_an_unambiguous_scope_on_the_authenticated_resource_token_can_admit_the_request()
    {
        var directory = Directory.CreateTempSubdirectory();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var signing = Certificate(directory, "signing");
            using var encryption = Certificate(directory, "encryption");
            var account = AuthorizationData.ForAuthenticatedUser("17", 42, [], ["access.apps.api", "access.apps.hub"]);
            await using var app = Host(directory, new(Account: account));
            await app.StartAsync(ct);
            using var client = app.GetTestClient();
            client.BaseAddress = _issuer;
            foreach (var claims in _invalidGrants)
            {
                client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, _resource, t => t.Claims = claims));
                using var refused = await client.GetAsync("/webhooks/events", ct);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            }
            client.DefaultRequestHeaders.Authorization = new("Bearer", AccessToken(signing, new Uri("https://other.example/"),
                t => t.Claims = new Dictionary<string, object> { ["scope"] = "webhooks:read", ["tid"] = "42" }));
            using var invalid = await client.GetAsync("/webhooks/events", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
            Assert.DoesNotContain("insufficient_scope", invalid.Headers.WwwAuthenticate.ToString());
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static readonly Dictionary<string, object>[] _invalidGrants =
    [
        new() { ["tid"] = "42" },
        new() { ["tid"] = "42", ["scope"] = "" },
        new() { ["tid"] = "42", ["scope"] = new[] { "webhooks:read" } },
        new() { ["tid"] = "42", ["scope"] = "webhooks:read", ["scp"] = "webhooks:read" },
        new() { ["tid"] = "42", ["scope"] = "webhooks:read", ["permission"] = "access.apps.hub" },
        new() { ["tid"] = "43", ["scope"] = "webhooks:read" }
    ];
}
