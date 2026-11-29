using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity.AssumeTenant;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class LoginSessionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string Password = "Password123!";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_logins_rotate_and_logout_independently()
    {
        // Arrange
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var first = await LoginAsync(client, world);
        var second = await LoginAsync(client, world);

        // Act
        using var crossed = await RefreshAsync(client, new Pair(first.AccessToken, second.RefreshToken));
        var rotatedFirst = await RotateAsync(client, first);
        var rotatedSecond = await RotateAsync(client, second);
        using var consumed = await RefreshAsync(client, first);
        using var logout = await PostAsync(client, "logout", rotatedFirst.AccessToken, null);
        using var revoked = await RefreshAsync(client, rotatedFirst);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, crossed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, consumed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, revoked.StatusCode);
        await RotateAsync(client, rotatedSecond);
    }

    [Fact]
    public async Task Concurrent_refreshes_return_exactly_one_usable_pair()
    {
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var pair = await LoginAsync(client, world);
        await AssertOneWinnerAsync(client, pair);
    }

    [Fact]
    public async Task Legacy_home_conversion_has_one_winner_and_clears_the_old_slot()
    {
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var pair = await LegacyAsync(world);
        using var logout = await PostAsync(client, "logout", pair.AccessToken, null);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        await AssertOneWinnerAsync(client, pair);

        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.SingleAsync(user => user.Id == world.Tenants[0].PlatformAdmin.Id, Ct);
        Assert.Null(user.RefreshTokenHash);
        Assert.Null(user.RefreshTokenExpireAt);
        Assert.Equal(1, await db.LoginSessions.CountAsync(session => session.UserId == user.Id, Ct));
    }

    [Fact]
    public async Task Unknown_session_id_cannot_consume_a_valid_legacy_credential()
    {
        // Arrange
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var legacy = await LegacyAsync(world);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.SingleAsync(user => user.Id == world.Tenants[0].PlatformAdmin.Id, Ct);
        var tokens = scope.ServiceProvider.GetRequiredService<IUserTokenService>();
        var options = new AccessTokenIssueOptions(user.TenantId) { Binding = LoginSessionBinding.Start() };
        var unrecognized = tokens.IssueAccessToken(user.ToUserEntity(), options);

        // Act
        using var refused = await RefreshAsync(client, new Pair(unrecognized.Token, legacy.RefreshToken));

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        await RotateAsync(client, legacy);
    }

    [Fact]
    public async Task Legacy_assumed_context_cannot_convert_or_transition_and_preserves_home_credential()
    {
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var home = await LegacyAsync(world);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.SingleAsync(user => user.Id == world.Tenants[0].PlatformAdmin.Id, Ct);
        var tokens = scope.ServiceProvider.GetRequiredService<IUserTokenService>();
        var assumed = tokens.IssueAccessToken(user.ToUserEntity(), new AccessTokenIssueOptions(world.Tenants[1].Id, user.Id));

        using var refused = await RefreshAsync(client, new Pair(assumed.Token, home.RefreshToken));
        using var exit = await PostAsync(client, "exit-assume", assumed.Token, null);
        using var enter = await PostAsync(client, "assume-tenant", home.AccessToken, new { tenantId = world.Tenants[1].Id });

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, exit.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, enter.StatusCode);
        await RotateAsync(client, home);
    }

    [Fact]
    public async Task Refresh_before_transition_retires_the_replacement_home_credential()
    {
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var home = await LoginAsync(client, world);
        var replacement = await RotateAsync(client, home);

        using var transition = await PostAsync(client, "assume-tenant", home.AccessToken, new { tenantId = world.Tenants[1].Id });
        var assumed = await ReadPairAsync(transition);

        using var obsolete = await RefreshAsync(client, replacement);
        Assert.Equal(HttpStatusCode.BadRequest, obsolete.StatusCode);
        await RotateAsync(client, assumed);
    }

    [Fact]
    public async Task Transition_before_refresh_refuses_the_original_home_credential()
    {
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var home = await LoginAsync(client, world);

        using var transition = await PostAsync(client, "assume-tenant", home.AccessToken, new { tenantId = world.Tenants[1].Id });
        var assumed = await ReadPairAsync(transition);
        using var obsolete = await RefreshAsync(client, home);

        Assert.Equal(HttpStatusCode.BadRequest, obsolete.StatusCode);
        await RotateAsync(client, assumed);
    }

    [Fact]
    public async Task Audit_failure_rolls_back_session_transition()
    {
        // Arrange
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var home = await LoginAsync(client, world);
        using var scope = world.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<ILoginSessionStore>();
        var tokens = scope.ServiceProvider.GetRequiredService<IUserTokenService>();
        var source = (await tokens.ReadAccessTokenSessionAsync(home.AccessToken)).Value;
        var command = new AssumeTenantCommand(world.Tenants[1].Id);
        var target = new AccessTokenIssueOptions(command.TenantId, source.UserId) { Binding = source.Binding!.ChangeContext() };
        var transaction = new TenantTransitionTransaction<AssumeTenantCommand>(identity, app);

        // Act
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.Handle(command, async () =>
        {
            Assert.Same(identity.Database.GetDbConnection(), app.Database.GetDbConnection());
            Assert.Equal(1, await store.TransitionAsync(source, target, tokens.IssueRefreshToken(), Ct));
            throw new InvalidOperationException("Synthetic audit failure");
        }, Ct));

        // Assert
        await RotateAsync(client, home);
    }

    [Fact]
    public async Task Transition_wins_its_context_even_when_refresh_runs_concurrently()
    {
        var world = await PrepareAsync();
        using var client = world.AnonymousClient();
        var other = await LoginAsync(client, world);
        var home = await LoginAsync(client, world);
        var refresh = RefreshAsync(client, home);
        var transition = PostAsync(client, "assume-tenant", home.AccessToken, new { tenantId = world.Tenants[1].Id });
        await Task.WhenAll(refresh, transition);
        using var refreshResponse = await refresh;
        using var transitionResponse = await transition;
        var assumed = await ReadPairAsync(transitionResponse);

        if (refreshResponse.IsSuccessStatusCode)
        {
            using var obsolete = await RefreshAsync(client, await ReadPairAsync(refreshResponse));
            Assert.Equal(HttpStatusCode.BadRequest, obsolete.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, refreshResponse.StatusCode);
        }

        var rotated = await RotateAsync(client, assumed);
        using var exit = await PostAsync(client, "exit-assume", rotated.AccessToken, null);
        var returned = await ReadPairAsync(exit);
        using var staleLogout = await PostAsync(client, "logout", home.AccessToken, null);
        Assert.Equal(HttpStatusCode.BadRequest, staleLogout.StatusCode);
        await RotateAsync(client, returned);
        await RotateAsync(client, other);
    }

    private async Task<IntegrationTestWorld> PrepareAsync() => await fixture.PrepareWorldAsync(
        IntegrationWorldOptions.MultiTenant with { DefaultPassword = Password }, Ct);

    private static async Task AssertOneWinnerAsync(HttpClient client, Pair pair)
    {
        var responses = await Task.WhenAll(RefreshAsync(client, pair), RefreshAsync(client, pair));
        using var first = responses[0];
        using var second = responses[1];
        var winner = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.BadRequest);
        await RotateAsync(client, await ReadPairAsync(winner));
    }

    private static async Task<Pair> LegacyAsync(IntegrationTestWorld world)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.SingleAsync(user => user.Id == world.Tenants[0].PlatformAdmin.Id, Ct);
        var tokens = scope.ServiceProvider.GetRequiredService<IUserTokenService>();
        var refresh = tokens.IssueRefreshToken();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();
        user.RefreshTokenHash = hasher.HashPassword(user, refresh.Token);
        user.RefreshTokenExpireAt = refresh.ExpireAt;
        await db.SaveChangesAsync(Ct);
        return new Pair(tokens.IssueAccessToken(user.ToUserEntity()).Token, refresh.Token);
    }

    private static async Task<Pair> LoginAsync(HttpClient client, IntegrationTestWorld world)
    {
        var login = new { world.Tenants[0].PlatformAdmin.Email, Password };
        using var response = await PostAsync(client, "login", null, login);
        return await ReadPairAsync(response);
    }

    private static async Task<Pair> RotateAsync(HttpClient client, Pair pair)
    {
        using var response = await RefreshAsync(client, pair);
        return await ReadPairAsync(response);
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, Pair pair) =>
        PostAsync(client, "refresh-token", pair.AccessToken, new { pair.RefreshToken });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string action, string? bearer, object? body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/{action}");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<Pair> ReadPairAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Pair>(Ct) ?? throw new InvalidOperationException("Missing login response.");
    }

    private sealed record Pair(string AccessToken, string RefreshToken);
}
