using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Hosting;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.Infrastructure.Identity.Repositories;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.IntegrationTests;

/// <summary>
/// A host that adds the Keycloak provider refuses to start until <c>DefaultTenantId</c> names a tenant, a Keycloak
/// sign-in that still resolves no tenant is rejected with 403, and a mapped Keycloak sign-in runs at
/// <c>DefaultTenantId</c> whatever <c>tid</c> its token carries. An existing user at tenant 0 is refused, not moved.
/// Parallel first requests of one new user, each with its own token, all succeed and store one user.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed partial class KeycloakStartupValidationTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string KEYCLOAK_SECTION = "Endatix:Auth:Providers:Keycloak";
    private const string KEYCLOAK_ISSUER = "http://localhost:8080/realms/endatix";
    private const string KEYCLOAK_AUDIENCE = "endatix-hub";
    private const string KEYCLOAK_SIGNING_KEY = "keycloak-test-signing-key-at-least-32-bytes";
    private const string KEYCLOAK_SUBJECT = "0f6d8b28-e761-4033-8e84-2ddebcec49ce";
    private const string MAPPED_EXTERNAL_ROLE = "hub-admin";
    private const int PARALLEL_REQUESTS = 10;

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public async Task Host_with_keycloak_enabled_and_no_default_tenant_fails_to_start(string? defaultTenantId)
    {
        // Arrange
        await using var app = BuildKeycloakHost(defaultTenantId);

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        (await start.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain($"{KEYCLOAK_SECTION}:DefaultTenantId");
    }

    [Fact]
    public async Task Host_with_keycloak_enabled_and_a_default_tenant_starts()
    {
        // Arrange
        await using var app = BuildKeycloakHost(defaultTenantId: "1");

        // Act
        var start = () => app.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().NotThrowAsync();
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Keycloak_sign_in_without_a_tenant_gets_403_when_startup_validation_is_bypassed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = BuildKeycloakHost(defaultTenantId: "0", services =>
        {
            services.RemoveAll<IValidateOptions<KeycloakOptions>>();
            services.PostConfigure<JwtBearerOptions>("Keycloak", options =>
            {
                options.Configuration = new OpenIdConnectConfiguration { Issuer = KEYCLOAK_ISSUER };
                options.TokenValidationParameters.IssuerSigningKey = SigningKey();
            });
        });
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: "5", KEYCLOAK_SUBJECT));

        // Act
        using var response = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Mapped_keycloak_sign_in_runs_at_the_default_tenant_not_the_token_tid()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(tenantId, $"{subject}@example.com");
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: (tenantId + 4).ToString(), subject));

        // Act
        using var response = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ResponseTenantIdAsync(response, cancellationToken)).Should().Be(tenantId);
        (await KeycloakUserTenantsAsync(app, subject, cancellationToken)).Should().Equal(tenantId);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Keycloak_sign_in_of_an_existing_user_at_tenant_0_is_refused_and_not_moved()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var subject = Guid.NewGuid().ToString();
        var email = $"{subject}@example.com";
        await using var app = BuildMappedKeycloakHost(tenantId, email);
        await app.StartAsync(cancellationToken);
        var existingUserId = await SeedKeycloakUserAtTenant0Async(app, subject, email);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: tenantId.ToString(), subject));

        // Act
        using var response = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken);
        problem!.Detail.Should().Be("Your account is not approved for this tenant. Contact your administrator to be approved.");
        problem.Extensions.Should().ContainKey("traceId");
        using var scope = app.Services.CreateScope();
        var users = await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Users
            .AsNoTracking()
            .Where(user => user.AuthProvider == AuthProviders.Keycloak && user.ExternalSubjectId == subject)
            .Select(user => new { user.Id, user.TenantId })
            .ToListAsync(cancellationToken);
        users.Should().ContainSingle().Which.Should().Be(new { Id = existingUserId, TenantId = 0L });
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Keycloak_session_is_refused_on_its_next_request_after_an_administrator_lock_and_works_after_an_unlock()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(tenantId, $"{subject}@example.com");
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: tenantId.ToString(), subject));
        using (var before = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken))
        {
            before.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Act
        await SetKeycloakUserLockoutEndAsync(app, subject, DateTimeOffset.MaxValue);
        using var locked = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);
        await SetKeycloakUserLockoutEndAsync(app, subject, null);
        using var unlocked = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(locked, cancellationToken);
        unlocked.StatusCode.Should().Be(HttpStatusCode.OK);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Keycloak_session_whose_token_names_another_tenant_is_refused_after_a_lock_although_its_entry_is_cached()
    {
        // Arrange — the session reads its roles and lock in the default tenant, so its cache key must too.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, cancellationToken);
        var defaultTenantId = world.Tenants[0].Id;
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(defaultTenantId, $"{subject}@example.com");
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: world.Tenants[1].Id.ToString(), subject));
        using (var before = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken))
        {
            before.StatusCode.Should().Be(HttpStatusCode.OK, await before.Content.ReadAsStringAsync(cancellationToken));
        }

        // Act
        await SetKeycloakUserLockoutEndAsync(app, subject, DateTimeOffset.MaxValue);
        using var locked = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(locked, cancellationToken);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Keycloak_session_without_a_tenant_loses_a_permission_once_its_tenant_role_is_deactivated()
    {
        // Arrange — the role mapper reads the default tenant's roles; a session without a tenant keys on the any-tenant row.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await AccessVersionTestWorld.PrepareAsync(fixture, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(tenantId, $"{subject}@example.com", AccessVersionTestWorld.ROLE_NAME);
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: null, subject));
        var before = await MeAsync(client, cancellationToken);

        // Act
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var role = await db.Roles.SingleAsync(
                item => item.TenantId == tenantId && item.Name == AccessVersionTestWorld.ROLE_NAME, cancellationToken);
            role.IsActive = false;
            await db.SaveChangesAsync(cancellationToken);
        }

        var after = await MeAsync(client, cancellationToken);

        // Assert
        before.Should().Contain(Actions.Forms.View);
        after.Should().NotContain(Actions.Forms.View);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Keycloak_session_without_a_tenant_loses_a_custom_role_without_permissions_once_the_role_is_deleted()
    {
        // Arrange — deleting a role with no permissions saves only the role, so no lookup runs for the change.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var roleName = $"Custom{Guid.NewGuid():N}";
        await new IntegrationSeedBuilder(world.Services).SeedRoleAsync(tenantId, roleName, cancellationToken);
        var subject = Guid.NewGuid().ToString();
        await using var app = BuildMappedKeycloakHost(tenantId, $"{subject}@example.com", roleName);
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateKeycloakToken(tenantId: null, subject));
        var before = await MeAsync(client, cancellationToken);

        // Act
        using (var scope = app.Services.CreateScope())
        {
            var role = await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Roles
                .SingleAsync(item => item.TenantId == tenantId && item.Name == roleName, cancellationToken);
            await scope.ServiceProvider.GetRequiredService<IRolesRepository>().DeleteRoleAsync(role, cancellationToken);
        }

        var after = await MeAsync(client, cancellationToken);

        // Assert
        before.Should().Contain(roleName);
        after.Should().NotContain(roleName);
        await app.StopAsync(cancellationToken);
    }

    [Fact]
    public async Task Parallel_first_requests_of_a_new_keycloak_user_with_distinct_tokens_all_succeed_and_store_one_user()
    {
        // Arrange — each token has its own jti, so each request misses the authorization cache and builds access.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var subject = Guid.NewGuid().ToString();
        FakeIntrospection introspection = new($"{subject}@example.com");
        await using var app = BuildMappedKeycloakHost(tenantId, introspection);
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();

        // Act
        var statuses = await Task.WhenAll(Enumerable.Range(0, PARALLEL_REQUESTS).Select(async _ =>
        {
            using HttpRequestMessage request = new(HttpMethod.Get, new Uri("/api/auth/me", UriKind.Relative));
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                CreateKeycloakToken(tenantId.ToString(), subject, jti: Guid.NewGuid().ToString()));
            using var response = await client.SendAsync(request, cancellationToken);
            return response.StatusCode;
        }));

        // Assert
        statuses.Should().AllSatisfy(status => status.Should().Be(HttpStatusCode.OK));
        introspection.Calls.Should().Be(PARALLEL_REQUESTS, "no request reuses another's cached access");
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.AsNoTracking()
            .SingleAsync(item => item.AuthProvider == AuthProviders.Keycloak && item.ExternalSubjectId == subject, cancellationToken);
        (await db.UserLogins.CountAsync(login => login.UserId == user.Id, cancellationToken)).Should().Be(1);
        await app.StopAsync(cancellationToken);
    }

    private static async Task<string> MeAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(new Uri("/api/auth/me", UriKind.Relative), cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    /// <summary>Sets only the lock, through the user manager, as an administrator's lock or unlock saves it.</summary>
    private static async Task SetKeycloakUserLockoutEndAsync(WebApplication app, string subject, DateTimeOffset? lockoutEnd)
    {
        using var scope = app.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await userManager.Users.IgnoreQueryFilters()
            .SingleAsync(item => item.AuthProvider == AuthProviders.Keycloak && item.ExternalSubjectId == subject);
        (await userManager.SetLockoutEndDateAsync(user, lockoutEnd)).Succeeded.Should().BeTrue();
    }

    private WebApplication BuildMappedKeycloakHost(long tenantId, string email, string? mappedRole = null) =>
        BuildMappedKeycloakHost(tenantId, new FakeIntrospection(email), mappedRole);

    private WebApplication BuildMappedKeycloakHost(long tenantId, FakeIntrospection introspection, string? mappedRole = null) =>
        BuildKeycloakHost(tenantId.ToString(), services =>
        {
            services.PostConfigure<JwtBearerOptions>("Keycloak", options =>
            {
                options.Configuration = new OpenIdConnectConfiguration { Issuer = KEYCLOAK_ISSUER };
                options.TokenValidationParameters.IssuerSigningKey = SigningKey();
            });
            services.PostConfigure<KeycloakOptions>(options => options.Authorization = new()
            {
                RoleMappings = new() { [MAPPED_EXTERNAL_ROLE] = mappedRole ?? SystemRole.Admin.Name }
            });
            services.RemoveAll<IKeycloakTokenIntrospectionService>();
            services.AddSingleton<IKeycloakTokenIntrospectionService>(introspection);
        });

    private static async Task<long> SeedKeycloakUserAtTenant0Async(WebApplication app, string subject, string email)
    {
        using var scope = app.Services.CreateScope();
        AppUser user = new()
        {
            TenantId = 0,
            AuthProvider = AuthProviders.Keycloak,
            ExternalSubjectId = subject,
            UserName = ExternalAppUserProvisioner.BuildExternalUserName(AuthProviders.Keycloak, subject),
            Email = email,
            EmailConfirmed = true,
            LockoutEnabled = true
        };
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().CreateAsync(user);
        created.Succeeded.Should().BeTrue(string.Join("; ", created.Errors.Select(error => error.Description)));
        return user.Id;
    }

    private static async Task<List<long>> KeycloakUserTenantsAsync(WebApplication app, string subject, CancellationToken cancellationToken)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().Users
            .AsNoTracking()
            .Where(user => user.AuthProvider == AuthProviders.Keycloak && user.ExternalSubjectId == subject)
            .Select(user => user.TenantId)
            .ToListAsync(cancellationToken);
    }

    private static async Task<long> ResponseTenantIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return long.Parse(body.RootElement.GetProperty("tenantId").ToString(), CultureInfo.InvariantCulture);
    }

    private static SymmetricSecurityKey SigningKey() => new(Encoding.UTF8.GetBytes(KEYCLOAK_SIGNING_KEY));

    private static string CreateKeycloakToken(string? tenantId, string subject, string? jti = null)
    {
        List<Claim> claims = [new(JwtRegisteredClaimNames.Sub, subject)];
        if (tenantId is not null)
        {
            claims.Add(new(ClaimNames.TenantId, tenantId));
        }

        if (jti is not null)
        {
            claims.Add(new(JwtRegisteredClaimNames.Jti, jti));
        }

        JwtSecurityToken token = new(
            issuer: KEYCLOAK_ISSUER,
            audience: KEYCLOAK_AUDIENCE,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(SigningKey(), SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private WebApplication BuildKeycloakHost(string? defaultTenantId, Action<IServiceCollection>? configureTestServices = null)
    {
        var auth = IntegrationTestAuthSettings.FromEnvironment();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Staging });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = fixture.Database.ConnectionString,
            ["ConnectionStrings:DefaultConnection_DbProvider"] = fixture.Database.Provider.ToString(),
            ["Endatix:Data:EnableAutoMigrations"] = "false",
            ["Endatix:Data:SeedSampleData"] = "false",
            ["Endatix:Data:SeedSampleForms"] = "false",
            ["Endatix:Auth:Providers:EndatixJwt:SigningKey"] = auth.SigningKey,
            ["Endatix:Auth:Providers:EndatixJwt:Issuer"] = auth.Issuer,
            ["Endatix:Auth:Providers:EndatixJwt:Audiences:0"] = auth.Audience,
            ["Endatix:Submissions:AccessTokenSigningKey"] = auth.SigningKey,
            [$"{KEYCLOAK_SECTION}:Enabled"] = "true",
            [$"{KEYCLOAK_SECTION}:Issuer"] = KEYCLOAK_ISSUER,
            [$"{KEYCLOAK_SECTION}:Audience"] = KEYCLOAK_AUDIENCE,
            [$"{KEYCLOAK_SECTION}:ClientId"] = "endatix-hub",
            [$"{KEYCLOAK_SECTION}:ClientSecret"] = "client-secret",
            [$"{KEYCLOAK_SECTION}:RequireHttpsMetadata"] = "false",
            [$"{KEYCLOAK_SECTION}:DefaultTenantId"] = defaultTenantId,
            ["Logging:LogLevel:Default"] = "Warning",
        });
        builder.Host.ConfigureEndatixWithDefaults(endatix => endatix.Infrastructure.Security.AddKeycloakAuthProvider());
#pragma warning disable ASP0012 // Deferred on purpose: these overrides must run after Endatix's own registrations, which ConfigureEndatixWithDefaults also defers.
        builder.Host.ConfigureServices(services =>
        {
            BackgroundWorkRegistration.AddSwitchedOff(services);
            configureTestServices?.Invoke(services);
        });
#pragma warning restore ASP0012

        var app = builder.Build();
        app.UseEndatix();
        return app;
    }

    /// <summary>
    /// Stands in for the Keycloak introspection endpoint: one mapped role and a full profile. Counts its calls, one per
    /// access build.
    /// </summary>
    private sealed class FakeIntrospection(string email) : IKeycloakTokenIntrospectionService
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<Result<KeycloakTokenIntrospectionResult>> IntrospectAsync(
            string accessToken,
            KeycloakOptions keycloakOptions,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Result.Success(new KeycloakTokenIntrospectionResult(
                [MAPPED_EXTERNAL_ROLE],
                new ExternalIdentityProfile(email, "Keycloak user"))));
        }
    }
}
