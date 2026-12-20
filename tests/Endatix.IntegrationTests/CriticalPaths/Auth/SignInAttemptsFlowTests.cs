using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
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
    private static readonly DateTimeOffset _earlierSignIn = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Sign_in_is_refused_once_an_administrator_locks_the_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        await LockAsync(account, ct);

        // Act
        using var anonymous = new SignInClient(world.AnonymousClient());
        using var response = await anonymous.SignInAsync(creator.Email, SEED_PASSWORD, ct);

        // Assert
        Assert.False(response.IsSuccessStatusCode, $"Sign-in returned {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Sign_in_answers_a_locked_account_like_a_wrong_password_and_an_unknown_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        var other = world.Tenants[0].Admin;
        await LockAsync(account, ct);
        using var anonymous = new SignInClient(world.AnonymousClient());

        // Act
        var lockedRight = await anonymous.AnswerAsync(creator.Email, SEED_PASSWORD, ct);
        var lockedWrong = await anonymous.AnswerAsync(creator.Email, WRONG_PASSWORD, ct);
        var activeWrong = await anonymous.AnswerAsync(other.Email, WRONG_PASSWORD, ct);
        var unknown = await anonymous.AnswerAsync($"nobody-{Guid.NewGuid():N}@example.com", SEED_PASSWORD, ct);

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
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());

        // Act
        using var response = await anonymous.SignInAsync(creator.Email, WRONG_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(1, state.AccessFailedCount);
    }

    [Fact]
    public async Task A_successful_sign_in_resets_the_count()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());
        await anonymous.WrongPasswordsAsync(creator.Email, 2, ct);

        // Act
        using var response = await anonymous.SignInAsync(creator.Email, SEED_PASSWORD, ct);

        // Assert
        response.EnsureSuccessStatusCode();
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(0, state.AccessFailedCount);
    }

    [Fact]
    public async Task Five_wrong_passwords_refuse_sign_in_for_15_minutes_then_the_right_password_works()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());
        var before = DateTimeOffset.UtcNow;
        await anonymous.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS, ct);

        // Act
        var refused = await anonymous.AnswerAsync(creator.Email, SEED_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        var locked = await ReadStateAsync(account, ct);
        Assert.NotNull(locked.LockoutEnd);
        Assert.InRange(locked.LockoutEnd.Value, before + _lockDuration, DateTimeOffset.UtcNow + _lockDuration);

        // Act: the lock ends
        await ChangeAsync(account, user => user.LockoutEnd = DateTimeOffset.UtcNow.AddSeconds(-1), ct);
        using var afterLock = await anonymous.SignInAsync(creator.Email, SEED_PASSWORD, ct);

        // Assert
        afterLock.EnsureSuccessStatusCode();
        Assert.Equal(0, (await ReadStateAsync(account, ct)).AccessFailedCount);
    }

    [Fact]
    public async Task Wrong_passwords_never_shorten_an_administrators_lock()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        await LockAsync(account, ct);
        using var anonymous = new SignInClient(world.AnonymousClient());

        // Act
        await anonymous.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS + 1, ct);
        using var response = await anonymous.SignInAsync(creator.Email, SEED_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var state = await ReadStateAsync(account, ct);
        Assert.NotNull(state.LockoutEnd);
        Assert.True(state.LockoutEnd.Value.Year == 9999, $"The lock ends at {state.LockoutEnd:O}.");
    }

    [Fact]
    public async Task Unlocking_the_account_resets_the_count()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());
        await anonymous.WrongPasswordsAsync(creator.Email, 3, ct);
        await LockAsync(account, ct);

        // Act
        await UnlockAsync(account, ct);

        // Assert
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(0, state.AccessFailedCount);
        Assert.Null(state.LockoutEnd);
    }

    [Fact]
    public async Task Parallel_wrong_passwords_each_count_one_attempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());

        // Act
        var responses = await Task.WhenAll(Enumerable.Range(0, MAX_ATTEMPTS - 1)
            .Select(_ => anonymous.SignInAsync(creator.Email, WRONG_PASSWORD, ct)));
        foreach (var response in responses)
        {
            response.Dispose();
        }

        // Assert
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(MAX_ATTEMPTS - 1, state.AccessFailedCount);
        Assert.Null(state.LockoutEnd);
    }

    [Fact]
    public async Task Sign_in_attempts_never_lock_an_account_that_signs_in_through_an_external_provider()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        await MakeExternalAsync(account, ct);
        using var anonymous = new SignInClient(world.AnonymousClient());

        // Act
        await anonymous.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS, ct);

        // Assert
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(0, state.AccessFailedCount);
        Assert.Null(state.LockoutEnd);
    }

    [Fact]
    public async Task Ten_parallel_wrong_passwords_all_get_the_usual_answer_and_lock_the_account()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());

        // Act
        var responses = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => anonymous.SignInAsync(creator.Email, WRONG_PASSWORD, ct)));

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

        var state = await ReadStateAsync(account, ct);
        Assert.True(state.LockoutEnd > DateTimeOffset.UtcNow, "The account is not locked.");
    }

    [Fact]
    public async Task Twenty_parallel_sign_ins_to_one_account_all_succeed()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());
        await anonymous.WrongPasswordsAsync(creator.Email, 2, ct);

        // Act
        var refreshTokens = await anonymous.RightPasswordsAtOnceAsync(creator.Email, 20, ct);

        // Assert
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(0, state.AccessFailedCount);
        Assert.Null(state.LockoutEnd);

        // One refresh token per account: the last sign-in written is the one that can renew.
        var session = await ReadSessionAsync(account, ct);
        Assert.NotNull(session.LastLoginAt);
        Assert.True(session.RefreshTokenExpireAt > DateTime.UtcNow, $"The refresh token expires at {session.RefreshTokenExpireAt:O}.");
        Assert.Single(refreshTokens, token => session.Verifies(token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_session_stored_from_an_account_loaded_before_the_lock_keeps_the_lock(bool signIn)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        await ChangeAsync(account, user => user.LastLoginAt = _earlierSignIn, ct);
        using var scope = world.Services.CreateScope();
        var (authService, sessionStamp) = await AuthServiceWithLoadedAccountAsync(scope, account);
        using var anonymous = new SignInClient(world.AnonymousClient());
        await anonymous.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS, ct);
        var expireAt = DateTime.UtcNow.AddDays(1);

        // Act: a sign-in or a renewal
        var result = signIn
            ? await authService.PersistLoginSessionAsync(creator.Id, "refresh-token", expireAt, sessionStamp, ct)
            : await authService.StoreRefreshToken(creator.Id, "refresh-token", expireAt, sessionStamp, ct);

        // Assert
        Assert.True(result.IsSuccess);
        var state = await ReadStateAsync(account, ct);
        Assert.True(state.LockoutEnd > DateTimeOffset.UtcNow, "The lock was cleared.");
        Assert.Equal(0, state.AccessFailedCount);
        var session = await ReadSessionAsync(account, ct);
        Assert.True(session.Verifies("refresh-token"), "The refresh token was not stored.");

        // A sign-in sets the sign-in time; a renewal leaves it alone.
        Assert.True(signIn ? session.LastLoginAt > _earlierSignIn : session.LastLoginAt == _earlierSignIn,
            $"The sign-in time is {session.LastLoginAt:O}.");
    }

    [Fact]
    public async Task A_sign_in_session_for_a_missing_account_is_not_stored()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, _) = await PrepareAsync(ct);
        using var scope = world.Services.CreateScope();
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();

        // Act
        var result = await authService.PersistLoginSessionAsync(long.MaxValue, "refresh-token", DateTime.UtcNow.AddDays(1), "session-stamp", ct);

        // Assert
        Assert.False(result.IsSuccess);
    }

    private async Task<(IntegrationTestWorld World, SeededUser Creator)> PrepareAsync(CancellationToken ct)
    {
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        return (world, world.Tenants[0].Creator);
    }

    private static async Task LockAsync(Account account, CancellationToken ct)
    {
        using var admin = await account.World.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync($"/api/users/{account.UserId}/lockout", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task UnlockAsync(Account account, CancellationToken ct)
    {
        using var admin = await account.World.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync($"/api/users/{account.UserId}/unlock", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_wrong_password_after_a_temporary_lock_ends_counts_one_attempt_and_does_not_lock()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var anonymous = new SignInClient(world.AnonymousClient());
        await anonymous.WrongPasswordsAsync(creator.Email, MAX_ATTEMPTS, ct);
        await ChangeAsync(account, user => user.LockoutEnd = DateTimeOffset.UtcNow.AddSeconds(-1), ct);

        // Act
        using var response = await anonymous.SignInAsync(creator.Email, WRONG_PASSWORD, ct);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var state = await ReadStateAsync(account, ct);
        Assert.Equal(1, state.AccessFailedCount);
        Assert.True(state.LockoutEnd <= DateTimeOffset.UtcNow, $"The account is locked until {state.LockoutEnd:O}.");
    }

    private static async Task<UserState> ReadStateAsync(Account account, CancellationToken ct)
    {
        using var scope = account.World.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Id == account.UserId)
            .Select(user => new UserState(user.AccessFailedCount, user.LockoutEnd))
            .SingleAsync(ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_later_save_of_an_account_loaded_before_the_session_was_stored_keeps_the_new_session(bool signIn)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var (world, creator) = await PrepareAsync(ct);
        var account = new Account(world, creator.Id);
        using var scope = world.Services.CreateScope();
        var (authService, sessionStamp) = await AuthServiceWithLoadedAccountAsync(scope, account);
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var expireAt = DateTime.UtcNow.AddDays(1);
        _ = signIn
            ? await authService.PersistLoginSessionAsync(creator.Id, "refresh-token", expireAt, sessionStamp, ct)
            : await authService.StoreRefreshToken(creator.Id, "refresh-token", expireAt, sessionStamp, ct);
        var stored = await ReadSessionAsync(account, ct);

        // Act
        var loaded = await userManager.FindByIdAsync(creator.Id.ToString());
        var saved = await userManager.UpdateAsync(loaded!);

        // Assert
        Assert.True(saved.Succeeded);
        var session = await ReadSessionAsync(account, ct);
        Assert.True(session.Verifies("refresh-token"), "The save wrote the old refresh token back.");
        Assert.Equal(stored.LastLoginAt, session.LastLoginAt);
    }

    /// <summary>
    /// The auth service of <paramref name="scope"/>, whose context already tracks the account's row as it is now, the
    /// way a request that loaded the user earlier holds it.
    /// </summary>
    private static async Task<(IAuthService AuthService, string SessionStamp)> AuthServiceWithLoadedAccountAsync(
        IServiceScope scope, Account account)
    {
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var loaded = await userManager.FindByIdAsync(account.UserId.ToString()) ?? throw new InvalidOperationException("No account.");
        return (scope.ServiceProvider.GetRequiredService<IAuthService>(), SessionStamp.Of(loaded.SecurityStamp));
    }

    private static async Task<StoredSession> ReadSessionAsync(Account account, CancellationToken ct)
    {
        using var scope = account.World.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(user => user.Id == account.UserId, ct);
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();
        return new StoredSession(user, hasher);
    }

    private static async Task ChangeAsync(Account account, Action<AppUser> change, CancellationToken ct)
    {
        using var scope = account.World.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        change(await db.Users.IgnoreQueryFilters().SingleAsync(user => user.Id == account.UserId, ct));
        await db.SaveChangesAsync(ct);
    }

    private static Task MakeExternalAsync(Account account, CancellationToken ct) =>
        ChangeAsync(account, user =>
        {
            user.AuthProvider = "keycloak";
            user.ExternalSubjectId = Guid.NewGuid().ToString("N");
            user.PasswordHash = null;
        }, ct);

    private sealed record Account(IntegrationTestWorld World, long UserId);

    /// <summary>An anonymous client that signs in.</summary>
    private sealed class SignInClient(HttpClient client) : IDisposable
    {
        public Task<HttpResponseMessage> SignInAsync(string email, string password, CancellationToken ct) =>
            client.PostAsJsonAsync("/api/auth/login", new { email, password }, ct);

        /// <summary>The status and the body without its per-request trace id, so two answers compare by content.</summary>
        public async Task<Answer> AnswerAsync(string email, string password, CancellationToken ct)
        {
            using var response = await SignInAsync(email, password, ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
            body?.Remove("traceId");
            return new Answer(response.StatusCode, body?.ToJsonString() ?? string.Empty);
        }

        /// <summary>Signs in with the right password <paramref name="count"/> times at once; every answer must be 200. Returns the refresh tokens.</summary>
        public async Task<IReadOnlyList<string>> RightPasswordsAtOnceAsync(string email, int count, CancellationToken ct)
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => SignInAsync(email, SEED_PASSWORD, ct)));
            try
            {
                Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                var bodies = await Task.WhenAll(responses.Select(response => response.Content.ReadFromJsonAsync<JsonObject>(ct)));
                return [.. bodies.Select(body => body!["refreshToken"]!.GetValue<string>())];
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }
        }

        public async Task WrongPasswordsAsync(string email, int count, CancellationToken ct)
        {
            for (var attempt = 0; attempt < count; attempt++)
            {
                using var response = await SignInAsync(email, WRONG_PASSWORD, ct);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
        }

        public void Dispose() => client.Dispose();
    }

    private sealed record Answer(HttpStatusCode Status, string Body);

    /// <summary>The account's stored session, checked the way renewal checks a refresh token.</summary>
    private sealed record StoredSession(AppUser User, IPasswordHasher<AppUser> Hasher)
    {
        public DateTimeOffset? LastLoginAt => User.LastLoginAt;

        public DateTime? RefreshTokenExpireAt => User.RefreshTokenExpireAt;

        public bool Verifies(string refreshToken) =>
            User.RefreshTokenHash is not null
            && Hasher.VerifyHashedPassword(User, User.RefreshTokenHash, refreshToken) == PasswordVerificationResult.Success;
    }

    private sealed record UserState(int AccessFailedCount, DateTimeOffset? LockoutEnd);
}
