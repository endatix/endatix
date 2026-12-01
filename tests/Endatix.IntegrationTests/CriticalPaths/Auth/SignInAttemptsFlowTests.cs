using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "CriticalPath")]
[Trait("Priority", "P0")]
public sealed class SignInAttemptsFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string SEED_PASSWORD = "Password123!";
    private const string WRONG_PASSWORD = "Wrong-" + SEED_PASSWORD;
    private const int MAX_ATTEMPTS = 5;
    private static readonly TimeSpan _lockDuration = TimeSpan.FromMinutes(15);

    [Fact]
    public async Task Sign_in_is_refused_once_an_administrator_locks_the_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        await LockAsync(world, creator.Id, ct);

        // Act
        using var anonymous = world.AnonymousClient();
        using var response = await SignInAsync(anonymous, creator.Email, SEED_PASSWORD, ct);

        // Assert
        Assert.False(response.IsSuccessStatusCode, $"Sign-in returned {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Sign_in_answers_a_locked_account_like_a_wrong_password_and_an_unknown_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var other = world.Tenants[0].Admin;
        await LockAsync(world, creator.Id, ct);
        using var anonymous = world.AnonymousClient();

        // Act
        var lockedRight = await AnswerAsync(anonymous, creator.Email, SEED_PASSWORD, ct);
        var lockedWrong = await AnswerAsync(anonymous, creator.Email, WRONG_PASSWORD, ct);
        var activeWrong = await AnswerAsync(anonymous, other.Email, WRONG_PASSWORD, ct);
        var unknown = await AnswerAsync(anonymous, $"nobody-{Guid.NewGuid():N}@example.com", SEED_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, lockedRight.Status);
        Assert.Equal(lockedWrong, lockedRight);
        Assert.Equal(activeWrong, lockedRight);
        Assert.Equal(unknown, lockedRight);
    }

    [Fact]
    public async Task A_wrong_password_counts_one_attempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var anonymous = world.AnonymousClient();

        // Act
        using var response = await SignInAsync(anonymous, creator.Email, WRONG_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var state = await ReadStateAsync(world, creator.Id, ct);
        Assert.Equal(1, state.AccessFailedCount);
    }

    [Fact]
    public async Task A_successful_sign_in_resets_the_count()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var anonymous = world.AnonymousClient();
        await WrongPasswordsAsync(anonymous, creator.Email, 2, ct);

        // Act
        using var response = await SignInAsync(anonymous, creator.Email, SEED_PASSWORD, ct);

        // Assert
        response.EnsureSuccessStatusCode();
        var state = await ReadStateAsync(world, creator.Id, ct);
        Assert.Equal(0, state.AccessFailedCount);
    }

    [Fact]
    public async Task Five_wrong_passwords_refuse_sign_in_for_15_minutes_then_the_right_password_works()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var anonymous = world.AnonymousClient();
        var before = DateTimeOffset.UtcNow;
        await WrongPasswordsAsync(anonymous, creator.Email, MAX_ATTEMPTS, ct);

        // Act
        var refused = await AnswerAsync(anonymous, creator.Email, SEED_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        var locked = await ReadStateAsync(world, creator.Id, ct);
        Assert.NotNull(locked.LockoutEnd);
        Assert.InRange(locked.LockoutEnd.Value, before + _lockDuration, DateTimeOffset.UtcNow + _lockDuration);

        // Act: the lock ends
        await SetLockoutEndAsync(world, creator.Id, DateTimeOffset.UtcNow.AddSeconds(-1), ct);
        using var afterLock = await SignInAsync(anonymous, creator.Email, SEED_PASSWORD, ct);

        // Assert
        afterLock.EnsureSuccessStatusCode();
        Assert.Equal(0, (await ReadStateAsync(world, creator.Id, ct)).AccessFailedCount);
    }

    [Fact]
    public async Task Wrong_passwords_never_shorten_an_administrators_lock()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        await LockAsync(world, creator.Id, ct);
        using var anonymous = world.AnonymousClient();

        // Act
        await WrongPasswordsAsync(anonymous, creator.Email, MAX_ATTEMPTS + 1, ct);
        using var response = await SignInAsync(anonymous, creator.Email, SEED_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var state = await ReadStateAsync(world, creator.Id, ct);
        Assert.NotNull(state.LockoutEnd);
        Assert.True(state.LockoutEnd.Value.Year == 9999, $"The lock ends at {state.LockoutEnd:O}.");
    }

    [Fact]
    public async Task Unlocking_the_account_resets_the_count()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var anonymous = world.AnonymousClient();
        await WrongPasswordsAsync(anonymous, creator.Email, 3, ct);
        await LockAsync(world, creator.Id, ct);

        // Act
        await UnlockAsync(world, creator.Id, ct);

        // Assert
        var state = await ReadStateAsync(world, creator.Id, ct);
        Assert.Equal(0, state.AccessFailedCount);
        Assert.Null(state.LockoutEnd);
    }

    [Fact]
    public async Task Ten_parallel_wrong_passwords_all_get_the_usual_answer_and_lock_the_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        using var anonymous = world.AnonymousClient();

        // Act
        var responses = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => SignInAsync(anonymous, creator.Email, WRONG_PASSWORD, ct)));

        // Assert
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }

        var state = await ReadStateAsync(world, creator.Id, ct);
        Assert.True(state.LockoutEnd > DateTimeOffset.UtcNow, "The account is not locked.");
    }

    private async Task<(IntegrationTestWorld World, SeededUser Creator)> PrepareAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        return (world, world.Tenants[0].Creator);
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

    private static async Task WrongPasswordsAsync(HttpClient client, string email, int count, CancellationToken ct)
    {
        for (var attempt = 0; attempt < count; attempt++)
        {
            using var response = await SignInAsync(client, email, WRONG_PASSWORD, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string email, string password, CancellationToken ct) =>
        client.PostAsJsonAsync("/api/auth/login", new { email, password }, ct);

    /// <summary>The status and the body without its per-request trace id, so two answers compare by content.</summary>
    private static async Task<Answer> AnswerAsync(HttpClient client, string email, string password, CancellationToken ct)
    {
        using var response = await SignInAsync(client, email, password, ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
        body?.Remove("traceId");
        return new Answer(response.StatusCode, body?.ToJsonString() ?? string.Empty);
    }

    private static async Task<UserState> ReadStateAsync(IntegrationTestWorld world, long userId, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new UserState(user.AccessFailedCount, user.LockoutEnd))
            .SingleAsync(ct);
    }

    private static async Task SetLockoutEndAsync(IntegrationTestWorld world, long userId, DateTimeOffset lockoutEnd, CancellationToken ct)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(user => user.Id == userId, ct);
        user.LockoutEnd = lockoutEnd;
        await db.SaveChangesAsync(ct);
    }

    private sealed record Answer(HttpStatusCode Status, string Body);

    private sealed record UserState(int AccessFailedCount, DateTimeOffset? LockoutEnd);
}
