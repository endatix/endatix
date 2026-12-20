using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>Renewing a session stores the new refresh token only over the one renewal checked.</summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class SessionRenewalFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string INVALID_REFRESH_TOKEN = "The supplied refresh token is invalid!";

    [Fact]
    public async Task A_renewal_returns_a_new_refresh_token_and_the_old_one_no_longer_renews()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (account, email) = await PrepareAsync(ct);
        using var anonymous = account.World.AnonymousClient();
        var signedIn = await SignInAsync(anonymous, email, ct);

        // Act
        using var renewal = await RenewAsync(anonymous, signedIn, ct);

        // Assert
        Assert.Equal(HttpStatusCode.OK, renewal.StatusCode);
        var renewed = await ReadTokensAsync(renewal, ct);
        Assert.NotEqual(signedIn.RefreshToken, renewed.RefreshToken);
        Assert.True(await VerifiesAsync(account, renewed.RefreshToken, ct), "The new refresh token was not stored.");

        // Act: the old refresh token again
        using var again = await RenewAsync(anonymous, signedIn, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.True(await VerifiesAsync(account, renewed.RefreshToken, ct), "A refused renewal changed the stored refresh token.");
    }

    [Fact]
    public async Task A_renewal_whose_session_was_cleared_after_it_was_checked_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (account, email) = await PrepareAsync(ct);
        using var anonymous = account.World.AnonymousClient();
        var signedIn = await SignInAsync(anonymous, email, ct);
        using var scope = account.World.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateRefreshToken(account.UserId, signedIn.RefreshToken, ct)).IsSuccess);
        var sessionStamp = await SessionStampAsync(scope, account.UserId, ct);
        await ChangeAsync(account, user => user.RefreshTokenHash = null, ct);

        // Act
        var result = await authService.StoreRefreshToken(
            account.UserId, "renewed-refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(INVALID_REFRESH_TOKEN, Assert.Single(result.ValidationErrors).ErrorMessage);
        Assert.Null(await ReadRefreshTokenHashAsync(account, ct));
    }

    [Fact]
    public async Task A_renewal_whose_session_a_sign_in_replaced_after_it_was_checked_stores_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (account, email) = await PrepareAsync(ct);
        using var anonymous = account.World.AnonymousClient();
        var signedIn = await SignInAsync(anonymous, email, ct);
        using var scope = account.World.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        Assert.True((await authService.ValidateRefreshToken(account.UserId, signedIn.RefreshToken, ct)).IsSuccess);
        var sessionStamp = await SessionStampAsync(scope, account.UserId, ct);
        var signedInAgain = await SignInAsync(anonymous, email, ct);

        // Act
        var result = await authService.StoreRefreshToken(
            account.UserId, "renewed-refresh-token", DateTime.UtcNow.AddDays(1), sessionStamp, ct);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(INVALID_REFRESH_TOKEN, Assert.Single(result.ValidationErrors).ErrorMessage);
        Assert.True(await VerifiesAsync(account, signedInAgain.RefreshToken, ct), "The later sign-in's refresh token was replaced.");
    }

    [Fact]
    public async Task Parallel_renewals_of_one_refresh_token_renew_once_and_refuse_the_rest()
    {
        // Arrange
        const int RENEWALS = 10;
        var ct = TestContext.Current.CancellationToken;
        var (account, email) = await PrepareAsync(ct);
        using var anonymous = account.World.AnonymousClient();
        var signedIn = await SignInAsync(anonymous, email, ct);

        // Act
        var responses = await Task.WhenAll(Enumerable.Range(0, RENEWALS).Select(_ => RenewAsync(anonymous, signedIn, ct)));

        // Assert
        try
        {
            var renewal = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            Assert.All(responses.Where(response => response != renewal),
                response => Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode));
            var renewed = await ReadTokensAsync(renewal, ct);
            Assert.True(await VerifiesAsync(account, renewed.RefreshToken, ct), "The one renewal's refresh token was not stored.");
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    private static async Task<string> SessionStampAsync(IServiceScope scope, long userId, CancellationToken ct)
    {
        var started = await scope.ServiceProvider.GetRequiredService<IAccountGate>().StartAsync(userId, ct);
        Assert.True(started.IsSuccess);
        return started.Value;
    }

    private async Task<(Account Account, string Email)> PrepareAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        var creator = world.Tenants[0].Creator;
        return (new Account(world, creator.Id), creator.Email);
    }

    private static async Task<Tokens> SignInAsync(HttpClient client, string email, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password = SEED_PASSWORD }, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadTokensAsync(response, ct);
    }

    private static async Task<HttpResponseMessage> RenewAsync(HttpClient client, Tokens tokens, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh-token")
        {
            Content = JsonContent.Create(new { refreshToken = tokens.RefreshToken }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        return await client.SendAsync(request, ct);
    }

    private static async Task<Tokens> ReadTokensAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return new Tokens(body!["accessToken"]!.GetValue<string>(), body["refreshToken"]!.GetValue<string>());
    }

    /// <summary>Whether the account's stored refresh token is <paramref name="refreshToken"/>, checked the way renewal checks it.</summary>
    private static async Task<bool> VerifiesAsync(Account account, string refreshToken, CancellationToken ct)
    {
        var hash = await ReadRefreshTokenHashAsync(account, ct);
        using var scope = account.World.Services.CreateScope();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();
        return hash is not null
            && hasher.VerifyHashedPassword(new AppUser { Id = account.UserId }, hash, refreshToken) == PasswordVerificationResult.Success;
    }

    private static async Task<string?> ReadRefreshTokenHashAsync(Account account, CancellationToken ct)
    {
        using var scope = account.World.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Id == account.UserId)
            .Select(user => user.RefreshTokenHash)
            .SingleAsync(ct);
    }

    private static async Task ChangeAsync(Account account, Action<AppUser> change, CancellationToken ct)
    {
        using var scope = account.World.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        change(await db.Users.IgnoreQueryFilters().SingleAsync(user => user.Id == account.UserId, ct));
        await db.SaveChangesAsync(ct);
    }

    private sealed record Account(IntegrationTestWorld World, long UserId);

    private sealed record Tokens(string AccessToken, string RefreshToken);
}
