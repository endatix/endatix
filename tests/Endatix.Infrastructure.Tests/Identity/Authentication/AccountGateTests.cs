using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed class AccountGateTests
{
    private const long USER_ID = 41;
    private const string SECURITY_STAMP = "SECURITY-STAMP";

    private readonly AppIdentityDbContext _db = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    [Fact]
    public async Task StartAsync_ActiveUser_ReturnsTheCurrentSessionStamp()
    {
        await AddUserAsync();

        var result = await Gate().StartAsync(USER_ID, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(SessionStamp.Of(SECURITY_STAMP));
    }

    [Fact]
    public async Task StartAsync_UserWithoutARefreshToken_Starts()
    {
        await AddUserAsync(refreshTokenHash: null);

        var result = await Gate().StartAsync(USER_ID, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task StartAsync_UserLockedByAnAdministrator_IsRefused()
    {
        await AddUserAsync(lockoutEnd: DateTimeOffset.MaxValue);

        var result = await Gate().StartAsync(USER_ID, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task StartAsync_MissingUser_IsRefused()
    {
        var result = await Gate().StartAsync(USER_ID, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task CanContinueAsync_CurrentStampWithoutARefreshToken_Continues()
    {
        await AddUserAsync(refreshTokenHash: null);

        var result = await Gate().CanContinueAsync(USER_ID, SessionStamp.Of(SECURITY_STAMP), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(SessionStamp.Of(SECURITY_STAMP));
    }

    [Fact]
    public async Task CanContinueAsync_StampFromBeforeARotation_IsRefused()
    {
        await AddUserAsync();

        var result = await Gate().CanContinueAsync(USER_ID, SessionStamp.Of("EARLIER-STAMP"), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task CanContinueAsync_UserLockedByAnAdministrator_IsRefused()
    {
        await AddUserAsync(lockoutEnd: DateTimeOffset.MaxValue);

        var result = await Gate().CanContinueAsync(USER_ID, SessionStamp.Of(SECURITY_STAMP), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task CanContinueAsync_TokenWithoutStamp_IsRefused()
    {
        await AddUserAsync();

        var result = await Gate().CanContinueAsync(USER_ID, sessionStamp: null, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task CanRenewAsync_CurrentStamp_Renews()
    {
        await AddUserAsync();

        var result = await Gate().CanRenewAsync(USER_ID, SessionStamp.Of(SECURITY_STAMP), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(SessionStamp.Of(SECURITY_STAMP));
    }

    [Fact]
    public async Task CanRenewAsync_TokenWithoutStamp_RenewsWithTheCurrentStamp()
    {
        await AddUserAsync(refreshTokenHash: null);

        var result = await Gate().CanRenewAsync(USER_ID, sessionStamp: null, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(SessionStamp.Of(SECURITY_STAMP));
    }

    [Fact]
    public async Task CanRenewAsync_StampFromBeforeARotation_IsRefused()
    {
        await AddUserAsync();

        var result = await Gate().CanRenewAsync(USER_ID, SessionStamp.Of("EARLIER-STAMP"), TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task CanRenewAsync_UserLockedByAnAdministrator_IsRefused()
    {
        await AddUserAsync(lockoutEnd: DateTimeOffset.MaxValue);

        var result = await Gate().CanRenewAsync(USER_ID, sessionStamp: null, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    private AccountGate Gate() => new(_db, NullLogger<AccountGate>.Instance);

    private async Task AddUserAsync(DateTimeOffset? lockoutEnd = null, string? refreshTokenHash = "refresh-token-hash")
    {
        _db.Users.Add(new AppUser
        {
            Id = USER_ID,
            TenantId = 1,
            UserName = "user@example.com",
            Email = "user@example.com",
            SecurityStamp = SECURITY_STAMP,
            LockoutEnd = lockoutEnd,
            RefreshTokenHash = refreshTokenHash,
            RefreshTokenExpireAt = refreshTokenHash is null ? null : DateTime.UtcNow.AddDays(7),
        });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();
    }
}
