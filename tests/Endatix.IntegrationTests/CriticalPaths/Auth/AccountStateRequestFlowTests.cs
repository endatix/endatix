using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.IntegrationTests;

/// <summary>An account change applies to access tokens issued before it, on their next request.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class AccountStateRequestFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string NEW_PASSWORD = "Changed-" + SEED_PASSWORD;
    private const string WRONG_PASSWORD = "Wrong-" + SEED_PASSWORD;
    private const string ME = "/api/auth/me";
    private const int MAX_ATTEMPTS = 5;

    [Theory]
    [InlineData(ME)]
    [InlineData("/api/forms")]
    public async Task An_access_token_issued_before_an_administrator_lock_is_refused_after_it(string route)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await AssertOkAsync(client, route, accessToken, ct);
        await LockAsync(world, creator.Id, ct);

        // Act
        using var response = await GetAsync(client, route, accessToken, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task An_access_token_issued_before_a_password_reset_is_refused_after_it()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await AssertOkAsync(client, ME, accessToken, ct);
        await ResetPasswordAsync(world, client, creator, ct);

        // Act
        using var response = await GetAsync(client, ME, accessToken, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task The_access_token_that_changed_the_password_is_refused_after_it()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await AssertOkAsync(client, ME, accessToken, ct);
        await ChangePasswordAsync(client, accessToken, ct);

        // Act
        using var response = await GetAsync(client, ME, accessToken, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task A_temporary_lock_after_wrong_passwords_leaves_open_sessions_working()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await AssertOkAsync(client, ME, accessToken, ct);
        for (var attempt = 0; attempt < MAX_ATTEMPTS; attempt++)
        {
            using var wrong = await SignInRawAsync(client, creator.Email, WRONG_PASSWORD, ct);
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }

        using (var locked = await SignInRawAsync(client, creator.Email, SEED_PASSWORD, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        }

        // Act
        using var response = await GetAsync(client, ME, accessToken, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task After_an_unlock_the_user_signs_in_and_works_again()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var earlier = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await LockAsync(world, creator.Id, ct);
        await UnlockAsync(world, creator.Id, ct);
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);

        // Act
        using var response = await GetAsync(client, ME, accessToken, ct);
        using var earlierResponse = await GetAsync(client, ME, earlier, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await RefusedSessionResponse.AssertEndedAsync(earlierResponse, ct);
    }

    [Fact]
    public async Task An_access_token_from_before_this_release_is_refused_for_a_locked_user()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var withoutStamp = AccessTokenWithoutStamp(creator);
        await AssertOkAsync(client, ME, withoutStamp, ct);
        await LockAsync(world, creator.Id, ct);

        // Act
        using var response = await GetAsync(client, ME, withoutStamp, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task A_lock_on_one_instance_refuses_the_next_request_on_another_instance()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await using EndatixWebApplicationFactory otherInstance = new(
            fixture.Database.ConnectionString, fixture.Database.Provider);
        using var otherClient = otherInstance.CreateClient();
        await AssertOkAsync(otherClient, ME, accessToken, ct);
        await LockAsync(world, creator.Id, ct);

        // Act
        using var response = await GetAsync(otherClient, ME, accessToken, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task The_access_token_that_signed_out_is_refused_on_its_next_request()
    {
        // Arrange: the token's cache entry is warm before and during the sign-out.
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await AssertOkAsync(client, ME, accessToken, ct);
        using (var signOut = await SendAsync(client, HttpMethod.Post, "/api/auth/logout", accessToken, body: null, ct))
        {
            signOut.EnsureSuccessStatusCode();
        }

        // Act
        using var response = await GetAsync(client, ME, accessToken, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task A_refused_request_that_accepts_no_json_still_gets_the_problem_body()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var client = world.AnonymousClient();
        var accessToken = await SignInAsync(client, creator.Email, SEED_PASSWORD, ct);
        await LockAsync(world, creator.Id, ct);
        using HttpRequestMessage request = new(HttpMethod.Get, ME);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("text/csv");

        // Act
        using var response = await client.SendAsync(request, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task A_platform_admin_session_in_another_tenant_is_refused_on_its_next_request_after_a_lock()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.MultiTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var platformAdmin = world.Tenants[0].PlatformAdmin;
        using var client = world.AnonymousClient();
        var home = await SignInAsync(client, platformAdmin.Email, SEED_PASSWORD, ct);
        var assumed = await AssumeAsync(client, home, world.Tenants[1].Id, ct);
        await AssertOkAsync(client, "/api/forms", assumed, ct);
        await LockDirectlyAsync(world, platformAdmin.Id, ct);

        // Act
        using var response = await GetAsync(client, "/api/forms", assumed, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    [Fact]
    public async Task A_platform_admin_session_in_another_tenant_is_refused_on_its_next_request_after_signing_out_at_home()
    {
        // Arrange — the session in the other tenant reads the admin's home tenant row, which the sign-out moves.
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.MultiTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var platformAdmin = world.Tenants[0].PlatformAdmin;
        using var client = world.AnonymousClient();
        var home = await SignInAsync(client, platformAdmin.Email, SEED_PASSWORD, ct);
        var assumed = await AssumeAsync(client, home, world.Tenants[1].Id, ct);
        await AssertOkAsync(client, "/api/forms", assumed, ct);
        using (var signOut = await SendAsync(client, HttpMethod.Post, "/api/auth/logout", home, body: null, ct))
        {
            signOut.EnsureSuccessStatusCode();
        }

        // Act
        using var response = await GetAsync(client, "/api/forms", assumed, ct);

        // Assert
        await RefusedSessionResponse.AssertEndedAsync(response, ct);
    }

    private async Task<(IntegrationTestWorld World, SeededUser User)> PrepareAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        return (world, world.Tenants[0].Creator);
    }

    private static Task<HttpResponseMessage> SignInRawAsync(HttpClient client, string email, string password, CancellationToken ct) =>
        client.PostAsJsonAsync("/api/auth/login", new { email, password }, ct);

    private static async Task<string> SignInAsync(HttpClient client, string email, string password, CancellationToken ct)
    {
        using var response = await SignInRawAsync(client, email, password, ct);
        Assert.True(response.IsSuccessStatusCode, $"Sign-in returned {(int)response.StatusCode}.");
        var tokens = await response.Content.ReadFromJsonAsync<SessionTokens>(ct);
        Assert.NotNull(tokens);
        return tokens.AccessToken;
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient client, string route, string accessToken, CancellationToken ct) =>
        SendAsync(client, HttpMethod.Get, route, accessToken, body: null, ct);

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string route, string accessToken, object? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, route);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client.SendAsync(request, ct);
    }

    private static async Task AssertOkAsync(HttpClient client, string route, string accessToken, CancellationToken ct)
    {
        using var response = await GetAsync(client, route, accessToken, ct);
        Assert.True(response.IsSuccessStatusCode, $"{route} returned {(int)response.StatusCode} before the change.");
    }

    private static async Task LockAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync($"/api/users/{userId}/lockout", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task UnlockAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync($"/api/users/{userId}/unlock", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<string> AssumeAsync(HttpClient client, string accessToken, long tenantId, CancellationToken ct)
    {
        using var response = await SendAsync(client, HttpMethod.Post, "/api/auth/assume-tenant", accessToken, new { tenantId }, ct);
        Assert.True(response.IsSuccessStatusCode, $"Switching tenants returned {(int)response.StatusCode}.");
        var tokens = await response.Content.ReadFromJsonAsync<SessionTokens>(ct);
        Assert.NotNull(tokens);
        return tokens.AccessToken;
    }

    /// <summary>An administrator's lock saved through the user manager, as the lock endpoint does (no tenant admin may lock a platform admin).</summary>
    private static async Task LockDirectlyAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await userManager.Users.IgnoreQueryFilters().SingleAsync(row => row.Id == userId, ct);
        (await userManager.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue)).Succeeded.Should().BeTrue();
        (await userManager.UpdateSecurityStampAsync(user)).Succeeded.Should().BeTrue();
    }

    private static async Task ChangePasswordAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        using var response = await SendAsync(
            client,
            HttpMethod.Post,
            "/api/my-account/change-password",
            accessToken,
            new { currentPassword = SEED_PASSWORD, newPassword = NEW_PASSWORD, confirmPassword = NEW_PASSWORD },
            ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task ResetPasswordAsync(IntegrationTestWorld world, HttpClient client, SeededUser user, CancellationToken ct)
    {
        string resetCode;
        using (var scope = world.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var appUser = await db.Users.IgnoreQueryFilters().SingleAsync(row => row.Id == user.Id, ct);
            var token = await userManager.GeneratePasswordResetTokenAsync(appUser);
            resetCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
        }

        using var response = await client.PostAsJsonAsync(
            "/api/account/reset-password",
            new { email = user.Email, resetCode, newPassword = NEW_PASSWORD, confirmPassword = NEW_PASSWORD },
            ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>A live token shaped like those issued before sessions carried a stamp.</summary>
    private static string AccessTokenWithoutStamp(SeededUser user)
    {
        var settings = IntegrationTestAuthSettings.Default;
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey));
        Claim[] claims =
        [
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(ClaimNames.Email, user.Email),
            new(ClaimNames.EmailVerified, "true"),
            new(ClaimNames.TenantId, user.TenantId.ToString()),
        ];
        var token = new JwtSecurityToken(
            issuer: settings.Issuer,
            audience: settings.Audience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed record SessionTokens(string AccessToken, string RefreshToken);
}
