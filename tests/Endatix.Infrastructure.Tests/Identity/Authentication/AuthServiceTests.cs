using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Tests;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public class AuthServiceTests
{
    private readonly UserManager<AppUser> _userManager;
    private readonly IPasswordHasher<AppUser> _passwordHasher;
    private readonly RecordingSignInAttempts _failedSignIns;
    private readonly AuthService _authService;
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private const string ACCOUNT_STAMP = "ACCOUNT-STAMP";
    private static readonly string _sessionStamp = SessionStamp.Of(ACCOUNT_STAMP);

    public AuthServiceTests()
    {
        _userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(),
            null, null, null, null, null, null, null, null);
        _passwordHasher = Substitute.For<IPasswordHasher<AppUser>>();
        _failedSignIns = new RecordingSignInAttempts();
        _authService = new AuthService(
            _userManager, _passwordHasher, _failedSignIns);
    }

    private const string RefreshToken = "refresh-token";
    private static readonly DateTime _refreshTokenExpireAt = DateTime.UtcNow.AddDays(7);

    [Fact]
    public async Task ValidateCredentials_NullEmail_ThrowsArgumentNullException()
    {
        // Arrange
        string? email = null;
        var password = "password";

        // Act
        var act = () => _authService.ValidateCredentials(email!, password, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("email", ErrorType.Null));
    }

    [Fact]
    public async Task ValidateCredentials_EmptyEmail_ThrowsArgumentException()
    {
        // Arrange
        var email = "";
        var password = "password";

        // Act
        var act = () => _authService.ValidateCredentials(email, password, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("email", ErrorType.Empty));
    }

    [Fact]
    public async Task ValidateCredentials_NullPassword_ThrowsArgumentNullException()
    {
        // Arrange
        var email = "email@example.com";
        string? password = null;

        // Act
        var act = () => _authService.ValidateCredentials(email, password!, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("password", ErrorType.Null));
    }

    [Fact]
    public async Task ValidateCredentials_EmptyPassword_ThrowsArgumentException()
    {
        // Arrange
        var email = "email@example.com";
        var password = "";

        // Act
        var act = () => _authService.ValidateCredentials(email, password, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("password", ErrorType.Empty));
    }

    [Fact]
    public async Task ValidateCredentials_UserNotFound_ReturnsInvalidResult()
    {
        // Arrange
        var email = "email@example.com";
        var password = "password";
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns((AppUser?)null);

        // Act
        var result = await _authService.ValidateCredentials(email, password, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain(AuthService.INVALID_CREDENTIALS_ERROR_MESSAGE);
    }

    #region Security and Privacy Tests

    /// <summary>
    /// OWASP A07: an unknown account must still pay the password-hashing cost, otherwise it
    /// answers measurably faster than a wrong password and accounts become enumerable by timing.
    /// </summary>
    [Fact]
    public async Task ValidateCredentials_UserNotFound_StillPerformsPasswordHashingWork()
    {
        // Arrange
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns((AppUser?)null);

        // Act
        var result = await _authService.ValidateCredentials("ghost@example.com", "password", CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        _passwordHasher.Received().VerifyHashedPassword(
            Arg.Any<AppUser>(),
            Arg.Any<string>(),
            "password");
    }

    /// <summary>
    /// Unknown account, unconfirmed email and wrong password must be indistinguishable.
    /// </summary>
    [Fact]
    public async Task ValidateCredentials_AllFailureModes_ReturnIdenticalResponses()
    {
        // Arrange
        var unconfirmed = new AppUser { EmailConfirmed = false };
        var confirmed = new AppUser { EmailConfirmed = true };

        _userManager.FindByEmailAsync("missing@example.com").Returns((AppUser?)null);
        _userManager.FindByEmailAsync("unconfirmed@example.com").Returns(unconfirmed);
        _userManager.FindByEmailAsync("wrongpass@example.com").Returns(confirmed);
        _userManager.CheckPasswordAsync(Arg.Any<AppUser>(), Arg.Any<string>()).Returns(false);

        // Act
        var missing = await _authService.ValidateCredentials("missing@example.com", "password", CancellationToken.None);
        var unconfirmedResult = await _authService.ValidateCredentials("unconfirmed@example.com", "password", CancellationToken.None);
        var wrongPassword = await _authService.ValidateCredentials("wrongpass@example.com", "password", CancellationToken.None);

        // Assert - same status, same single message, on every path.
        foreach (var result in new[] { missing, unconfirmedResult, wrongPassword })
        {
            result.Status.Should().Be(ResultStatus.Invalid);
            result.ValidationErrors.Should().ContainSingle()
                .Which.ErrorMessage.Should().Be(AuthService.INVALID_CREDENTIALS_ERROR_MESSAGE);
        }
    }

    /// <summary>
    /// Every refusal is recorded once, so an unknown, unconfirmed or locked account costs the same round trip as a
    /// wrong password.
    /// </summary>
    [Fact]
    public async Task ValidateCredentials_EveryRefusal_RecordsTheRefusalOnce()
    {
        // Arrange
        _userManager.FindByEmailAsync("missing@example.com").Returns((AppUser?)null);
        _userManager.FindByEmailAsync("unconfirmed@example.com").Returns(new AppUser { Id = 2, EmailConfirmed = false });
        _userManager.FindByEmailAsync("locked@example.com").Returns(new AppUser { Id = 3, EmailConfirmed = true, LockoutEnd = _now.AddMinutes(1) });
        _userManager.FindByEmailAsync("wrongpass@example.com").Returns(new AppUser { Id = 4, EmailConfirmed = true });
        _userManager.CheckPasswordAsync(Arg.Is<AppUser>(user => user.Id == 3), Arg.Any<string>()).Returns(true);
        _userManager.CheckPasswordAsync(Arg.Is<AppUser>(user => user.Id != 3), Arg.Any<string>()).Returns(false);
        string[] emails = ["missing@example.com", "unconfirmed@example.com", "locked@example.com", "wrongpass@example.com"];

        foreach (var email in emails)
        {
            _failedSignIns.Reset();

            // Act
            var result = await _authService.ValidateCredentials(email, "password", CancellationToken.None);

            // Assert
            result.Status.Should().Be(ResultStatus.Invalid, email);
            result.ValidationErrors.Should().ContainSingle()
                .Which.ErrorMessage.Should().Be(AuthService.INVALID_CREDENTIALS_ERROR_MESSAGE);
            _failedSignIns.Recorded.Should().ContainSingle();
            _failedSignIns.Cleared.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task ValidateCredentials_WrongPassword_RecordsTheRefusedAccount()
    {
        // Arrange
        var user = new AppUser { Id = 7, EmailConfirmed = true };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);
        _userManager.CheckPasswordAsync(user, Arg.Any<string>()).Returns(false);

        // Act
        await _authService.ValidateCredentials("email@example.com", "password", CancellationToken.None);

        // Assert
        _failedSignIns.Recorded.Should().Equal((7L, false));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task ValidateCredentials_LockedAccount_IsRefusedWithTheRightPassword(int? lockMinutes)
    {
        // Arrange
        var lockoutEnd = lockMinutes is null ? DateTimeOffset.MaxValue : _now.AddMinutes(lockMinutes.Value);
        var user = new AppUser { Id = 7, EmailConfirmed = true, LockoutEnd = lockoutEnd };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);
        _userManager.CheckPasswordAsync(user, Arg.Any<string>()).Returns(true);

        // Act
        var result = await _authService.ValidateCredentials("email@example.com", "password", CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        _failedSignIns.Recorded.Should().Equal((7L, true));
    }

    [Fact]
    public async Task ValidateCredentials_LockThatHasEnded_LetsTheRightPasswordIn()
    {
        // Arrange
        var user = new AppUser
        {
            Id = 7,
            TenantId = 1,
            UserName = "email@example.com",
            Email = "email@example.com",
            EmailConfirmed = true,
            LockoutEnd = _now.AddSeconds(-1),
            AccessFailedCount = 2,
        };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);
        _userManager.CheckPasswordAsync(user, Arg.Any<string>()).Returns(true);

        // Act
        var result = await _authService.ValidateCredentials("email@example.com", "password", CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _failedSignIns.Cleared.Should().Equal(7);
        _failedSignIns.Recorded.Should().BeEmpty();
        user.AccessFailedCount.Should().Be(0);
    }

    #endregion

    [Fact]
    public async Task ValidateCredentials_UserEmailNotConfirmed_ReturnsInvalidResult()
    {
        // Arrange
        var email = "email@example.com";
        var password = "password";
        var user = new AppUser { EmailConfirmed = false };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);

        // Act
        var result = await _authService.ValidateCredentials(email, password, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain(AuthService.INVALID_CREDENTIALS_ERROR_MESSAGE);
    }

    [Fact]
    public async Task ValidateCredentials_InvalidPassword_ReturnsInvalidResult()
    {
        // Arrange
        var email = "email@example.com";
        var password = "password";
        var user = new AppUser { EmailConfirmed = true };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);
        _userManager.CheckPasswordAsync(user, Arg.Any<string>()).Returns(false);

        // Act
        var result = await _authService.ValidateCredentials(email, password, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain(AuthService.INVALID_CREDENTIALS_ERROR_MESSAGE);
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task ValidateCredentials_ValidCredentials_ReturnsSuccessWithoutPersistingSession()
    {
        // Arrange
        var userId = 1;
        var tenantId = 1;
        var email = "email@example.com";
        var password = "password";
        var user = new AppUser
        {
            Id = userId,
            TenantId = tenantId,
            UserName = email,
            Email = email,
            EmailConfirmed = true
        };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);
        _userManager.CheckPasswordAsync(user, Arg.Any<string>()).Returns(true);

        // Act
        var result = await _authService.ValidateCredentials(email, password, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value.Id.Should().Be(userId);
        result.Value.TenantId.Should().Be(tenantId);
        result.Value.UserName.Should().Be(email);
        result.Value.Email.Should().Be(email);
        result.Value.IsVerified.Should().BeTrue();
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task PersistLoginSessionAsync_InvalidUserId_ThrowsArgumentException()
    {
        // Act
        var act = () => _authService.PersistLoginSessionAsync(
            0,
            RefreshToken,
            _refreshTokenExpireAt,
            _sessionStamp,
            CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("userId", ErrorType.ZeroOrNegative));
    }

    [Fact]
    public async Task PersistLoginSessionAsync_NullRefreshToken_ThrowsArgumentNullException()
    {
        // Act
        var act = () => _authService.PersistLoginSessionAsync(
            1,
            null!,
            _refreshTokenExpireAt,
            _sessionStamp,
            CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("refreshToken", ErrorType.Null));
    }

    [Fact]
    public async Task PersistLoginSessionAsync_NoAccountRow_ReturnsError()
    {
        // Arrange
        _failedSignIns.StoresSessions = false;

        // Act
        var result = await _authService.PersistLoginSessionAsync(
            1,
            RefreshToken,
            _refreshTokenExpireAt,
            _sessionStamp,
            CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task PersistLoginSessionAsync_ValidInput_StoresTheHashedRefreshTokenWithoutUpdatingTheUser()
    {
        // Arrange
        var userId = 1;
        _passwordHasher.HashPassword(Arg.Any<AppUser>(), RefreshToken).Returns("hashedToken");

        // Act
        var result = await _authService.PersistLoginSessionAsync(
            userId,
            RefreshToken,
            _refreshTokenExpireAt,
            _sessionStamp,
            CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _failedSignIns.Sessions.Should().Equal(new SignInSession(userId, "hashedToken", _refreshTokenExpireAt, ACCOUNT_STAMP));
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task ValidateRefreshToken_InvalidUserId_ThrowsArgumentException()
    {
        // Arrange
        var userId = 0;
        var token = "token";

        // Act
        var act = () => _authService.ValidateRefreshToken(userId, token, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("userId", ErrorType.ZeroOrNegative));
    }

    [Fact]
    public async Task ValidateRefreshToken_NullToken_ThrowsArgumentNullException()
    {
        // Arrange
        var userId = 1;
        string? token = null;

        // Act
        var act = () => _authService.ValidateRefreshToken(userId, token!, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("refreshToken", ErrorType.Null));
    }

    [Fact]
    public async Task ValidateRefreshToken_EmptyToken_ThrowsArgumentException()
    {
        // Arrange
        var userId = 1;
        var token = "";

        // Act
        var act = () => _authService.ValidateRefreshToken(userId, token, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("refreshToken", ErrorType.Empty));
    }

    [Fact]
    public async Task ValidateRefreshToken_UserNotFound_ReturnsInvalidResult()
    {
        // Arrange
        var userId = 1;
        var token = "token";
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns((AppUser?)null);

        // Act
        var result = await _authService.ValidateRefreshToken(userId, token, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain("Invalid input");
    }

    [Fact]
    public async Task ValidateRefreshToken_InvalidToken_ReturnsInvalidResult()
    {
        // Arrange
        var userId = 1;
        var token = "token";
        var user = new AppUser { RefreshTokenHash = "hash", RefreshTokenExpireAt = DateTime.UtcNow.AddDays(1) };
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns(user);
        _passwordHasher.VerifyHashedPassword(user, user.RefreshTokenHash, Arg.Any<string>())
            .Returns(PasswordVerificationResult.Failed);

        // Act
        var result = await _authService.ValidateRefreshToken(userId, token, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain("The supplied refresh token is invalid!");
    }

    [Fact]
    public async Task ValidateRefreshToken_ExpiredToken_ReturnsInvalidResult()
    {
        // Arrange
        var userId = 1;
        var token = "token";
        var user = new AppUser { RefreshTokenHash = "hash", RefreshTokenExpireAt = DateTime.UtcNow.AddDays(-1) };
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns(user);
        _passwordHasher.VerifyHashedPassword(user, user.RefreshTokenHash, Arg.Any<string>())
            .Returns(PasswordVerificationResult.Success);

        // Act
        var result = await _authService.ValidateRefreshToken(userId, token, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().NotBeNull();
        result.ValidationErrors.First().ErrorMessage.Should().Contain("The supplied refresh token is invalid!");
    }

    [Fact]
    public async Task ValidateRefreshToken_ValidToken_ReturnsSuccessResult()
    {
        // Arrange
        var userId = 1;
        var tenantId = 1;
        var email = "email@example.com";
        var token = "token";
        var hash = "hash";
        var expireAt = DateTime.UtcNow.AddDays(1);

        var user = new AppUser
        {
            Id = userId,
            TenantId = tenantId,
            UserName = email,
            Email = email,
            RefreshTokenHash = hash,
            RefreshTokenExpireAt = expireAt
        };
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns(user);
        _passwordHasher.VerifyHashedPassword(user, user.RefreshTokenHash, Arg.Any<string>())
            .Returns(PasswordVerificationResult.Success);

        // Act
        var result = await _authService.ValidateRefreshToken(userId, token, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value.Id.Should().Be(userId);
        result.Value.TenantId.Should().Be(tenantId);
        result.Value.UserName.Should().Be(email);
        result.Value.Email.Should().Be(email);
    }

    [Fact]
    public async Task PersistLoginSessionAsync_AfterValidateCredentials_StoresOnlyWhileTheCheckedRowStampHolds()
    {
        // Arrange
        await SignInWithPasswordAsync(userId: 1, securityStamp: ACCOUNT_STAMP);
        _failedSignIns.SecurityStamp = "LATER-STAMP";

        // Act
        var result = await _authService.PersistLoginSessionAsync(
            1, RefreshToken, _refreshTokenExpireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _failedSignIns.Sessions.Should().ContainSingle().Which.SecurityStamp.Should().Be(ACCOUNT_STAMP);
    }

    [Fact]
    public async Task PersistLoginSessionAsync_SessionStampReadAfterThePasswordCheckChanged_StoresNothing()
    {
        // Arrange
        await SignInWithPasswordAsync(userId: 1, securityStamp: ACCOUNT_STAMP);

        // Act
        var result = await _authService.PersistLoginSessionAsync(
            1, RefreshToken, _refreshTokenExpireAt, SessionStamp.Of("LATER-STAMP"), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be(AuthService.INVALID_CREDENTIALS_ERROR_MESSAGE);
        _failedSignIns.Sessions.Should().BeEmpty();
    }

    [Fact]
    public async Task PersistLoginSessionAsync_PasswordCheckChangedTheStamp_StoresWithTheChangedStamp()
    {
        // Arrange: a check that rehashes the password also changes the stamp, on the same row
        var user = await SignInWithPasswordAsync(userId: 1, securityStamp: "BEFORE-REHASH", stampAfterCheck: ACCOUNT_STAMP);

        // Act
        var result = await _authService.PersistLoginSessionAsync(
            user.Id, RefreshToken, _refreshTokenExpireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _failedSignIns.Sessions.Should().ContainSingle().Which.SecurityStamp.Should().Be(ACCOUNT_STAMP);
    }

    [Fact]
    public async Task StoreRefreshToken_SessionStampNotTheAccounts_StoresNothing()
    {
        // Act
        var result = await _authService.StoreRefreshToken(
            1, "token", DateTime.UtcNow.AddDays(1), SessionStamp.Of("EARLIER-STAMP"), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        _failedSignIns.Renewals.Should().BeEmpty();
    }

    private async Task<AppUser> SignInWithPasswordAsync(long userId, string securityStamp, string? stampAfterCheck = null)
    {
        var user = new AppUser
        {
            Id = userId,
            TenantId = 1,
            UserName = "email@example.com",
            Email = "email@example.com",
            EmailConfirmed = true,
            SecurityStamp = securityStamp,
        };
        _userManager.FindByEmailAsync(Arg.Any<string>()).Returns(user);
        _userManager.CheckPasswordAsync(user, Arg.Any<string>()).Returns(_ =>
        {
            user.SecurityStamp = stampAfterCheck ?? securityStamp;
            return true;
        });

        var validated = await _authService.ValidateCredentials(user.Email!, "password", CancellationToken.None);
        validated.IsSuccess.Should().BeTrue();
        return user;
    }

    [Fact]
    public async Task StoreRefreshToken_InvalidUserId_ThrowsArgumentException()
    {
        // Arrange
        var userId = 0;
        var token = "token";
        var expireAt = DateTime.UtcNow.AddDays(1);

        // Act
        var act = () => _authService.StoreRefreshToken(userId, token, expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("userId", ErrorType.ZeroOrNegative));
    }

    [Fact]
    public async Task StoreRefreshToken_NullToken_ThrowsArgumentNullException()
    {
        // Arrange
        var userId = 1;
        string? token = null;
        var expireAt = DateTime.UtcNow.AddDays(1);

        // Act
        var act = () => _authService.StoreRefreshToken(userId, token!, expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>()
            .WithMessage(ErrorMessages.GetErrorMessage("token", ErrorType.Null));
    }

    [Fact]
    public async Task StoreRefreshToken_EmptyToken_ThrowsArgumentException()
    {
        // Arrange
        var userId = 1;
        var token = "";
        var expireAt = DateTime.UtcNow.AddDays(1);

        // Act
        var act = () => _authService.StoreRefreshToken(userId, token, expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage(ErrorMessages.GetErrorMessage("token", ErrorType.Empty));
    }

    [Fact]
    public async Task StoreRefreshToken_UserNotFound_ReturnsUnauthorized()
    {
        // Arrange
        _failedSignIns.StoresSessions = false;

        // Act
        var result = await _authService.StoreRefreshToken(1, "token", DateTime.UtcNow.AddDays(1), _sessionStamp, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
    }

    [Fact]
    public async Task StoreRefreshToken_ValidInput_RenewsTheSessionWithoutUpdatingTheUser()
    {
        // Arrange
        var userId = 1;
        var expireAt = DateTime.UtcNow.AddDays(1);
        _passwordHasher.HashPassword(Arg.Any<AppUser>(), "token").Returns("hashedToken");

        // Act
        var result = await _authService.StoreRefreshToken(userId, "token", expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _failedSignIns.Renewals.Should().Equal(new SignInSession(userId, "hashedToken", expireAt, ACCOUNT_STAMP));
        _failedSignIns.Sessions.Should().BeEmpty();
        await _userManager.DidNotReceive().UpdateAsync(Arg.Any<AppUser>());
    }

    /// <summary>Keeps the user ids each call received, in order.</summary>
    private sealed class RecordingSignInAttempts : ISignInAttempts
    {
        public string? SecurityStamp { get; set; } = ACCOUNT_STAMP;

        public Task<string?> ReadSecurityStampAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult(SecurityStamp);

        public bool IsLockedOut(AppUser user) => AccountLock.IsLockedOut(user.LockoutEnd, _now);

        public List<(long? UserId, bool PasswordVerified)> Recorded { get; } = [];

        public List<long> Cleared { get; } = [];

        public Task RecordRefusedAsync(AppUser? user, bool passwordVerified)
        {
            Recorded.Add((user?.Id, passwordVerified));
            return Task.CompletedTask;
        }

        public Task ResetAsync(long userId, CancellationToken cancellationToken)
        {
            Cleared.Add(userId);
            return Task.CompletedTask;
        }

        public bool StoresSessions { get; set; } = true;

        public List<SignInSession> Sessions { get; } = [];

        public Task<bool> StoreSessionAsync(SignInSession session, CancellationToken cancellationToken)
        {
            Sessions.Add(session);
            return Task.FromResult(StoresSessions);
        }

        public List<SignInSession> Renewals { get; } = [];

        public Task<bool> RenewSessionAsync(SignInSession session, CancellationToken cancellationToken)
        {
            Renewals.Add(session);
            return Task.FromResult(StoresSessions);
        }

        public void Reset()
        {
            Recorded.Clear();
            Cleared.Clear();
        }
    }
}
