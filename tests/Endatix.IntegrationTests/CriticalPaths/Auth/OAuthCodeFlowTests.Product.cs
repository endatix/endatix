using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.IntegrationTests;

public sealed partial class OAuthCodeFlowTests
{
    [Fact]
    public async Task A_delegated_admin_is_bound_by_the_grant_even_when_native_Hub_access_can_read_the_same_catalogue()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Ct);
        using var native = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Ct);
        const string path = "api/webhooks/events";
        using var baseline = await native.GetAsync(path, Ct);
        baseline.EnsureSuccessStatusCode();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var signing = OAuthResourceValidationTests.Certificate(directory, "signing");
            using var encryption = OAuthResourceValidationTests.Certificate(directory, "encryption");
            await using var host = ((EndatixWebApplicationFactory)fixture.Factory)
                .WithWebHostBuilder(builder => ConfigureIssuer(builder, directory));
            using var client = host.CreateClient(ClientOptions());
            var admin = world.Tenants[0].Admin;
            client.DefaultRequestHeaders.Authorization = ProductBearer(admin, signing, "forms:read");
            using var limited = await client.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, limited.StatusCode);
            Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"webhooks:read\"", limited.Headers.WwwAuthenticate.ToString());
            using var mixed = await client.GetAsync("api/forms", Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, mixed.StatusCode);
            Assert.Equal("Bearer", mixed.Headers.WwwAuthenticate.ToString());
            await AssertMixedCreateClosedAsync(client);
            client.DefaultRequestHeaders.Authorization = ProductBearer(admin, signing, "forms:write webhooks:manage");
            await AssertMixedCreateClosedAsync(client);
            using var prepare = await client.PostAsJsonAsync("api/forms/1/draft/reviews", new { }, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, prepare.StatusCode);
            client.DefaultRequestHeaders.Authorization = ProductBearer(admin, signing, "webhooks:read");
            using var admitted = await client.GetAsync(path, Ct);
            admitted.EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Authorization = ProductBearer(world.Tenants[0].Creator, signing, "webhooks:read");
            await AssertCurrentRightsAsync(client, host.Services, world.Tenants[0].Creator);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static async Task AssertCurrentRightsAsync(HttpClient client, IServiceProvider services, SeededUser creator)
    {
        const string catalogue = "api/webhooks/events";
        using var initial = await client.GetAsync(catalogue, Ct);
        initial.EnsureSuccessStatusCode();
        using var scope = services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var roles = identity.UserRoles.Where(r => r.UserId == creator.Id).Select(r => r.RoleId);
        var grants = await identity.RolePermissions.Include(r => r.Permission)
            .Where(r => roles.Contains(r.RoleId)).ToDictionaryAsync(r => r.Permission.Name, Ct);
        foreach (var removed in new[] { Actions.Access.API, Actions.Access.Hub })
        {
            grants[removed].Revoke();
            await identity.SaveChangesAsync(Ct);
            await AssertSingleGrantRemovedAsync(client, removed);
            grants[removed].Grant();
            await identity.SaveChangesAsync(Ct);
            using var restored = await client.GetAsync(catalogue, Ct);
            restored.EnsureSuccessStatusCode();
        }
    }

    private static async Task AssertSingleGrantRemovedAsync(HttpClient client, string removed)
    {
        var me = await client.GetFromJsonAsync<AuthorizationData>("api/auth/me", Ct);
        Assert.DoesNotContain(removed, me!.Permissions);
        var retained = removed == Actions.Access.API ? Actions.Access.Hub : Actions.Access.API;
        Assert.Contains(retained, me.Permissions);
        Assert.Contains(Actions.Forms.View, me.Permissions);
        using var denied = await client.GetAsync("api/webhooks/events", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Empty(denied.Headers.WwwAuthenticate);
    }

    private static async Task AssertMixedCreateClosedAsync(HttpClient client)
    {
        using var create = await client.PostAsJsonAsync("api/forms", new
        {
            name = "Private fixture",
            isEnabled = true,
            formDefinitionSchema = new { },
            webHookSettings = new { }
        }, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.Equal("Bearer", create.Headers.WwwAuthenticate.ToString());
        Assert.Null(create.Headers.Location);
    }

    private static AuthenticationHeaderValue ProductBearer(SeededUser user,
        System.Security.Cryptography.X509Certificates.X509Certificate2 key, string scope) =>
        new("bEaReR", new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = ISSUER,
            Audience = RESOURCE,
            TokenType = "at+jwt",
            SigningCredentials = new X509SigningCredentials(key),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = user.Id.ToString(),
                ["tid"] = user.TenantId.ToString(),
                ["client_id"] = "endatix-cli",
                ["scope"] = scope
            }
        }));
}
