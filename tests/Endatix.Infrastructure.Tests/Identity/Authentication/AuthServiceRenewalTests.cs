using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using NSubstitute;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

/// <summary>A renewal stores its new refresh token only over the one it validated.</summary>
public class AuthServiceRenewalTests
{
    private const string VALIDATED_HASH = "validatedHash";
    private const string CURRENT_REFRESH_TOKEN = "refresh-token";
    private static readonly DateTime _expireAt = DateTime.UtcNow.AddDays(7);

    private readonly UserManager<AppUser> _userManager;
    private readonly IPasswordHasher<AppUser> _passwordHasher;
    private readonly RenewingSignInAttempts _signInAttempts = new();
    private readonly AuthService _authService;

    private const string ACCOUNT_STAMP = "ACCOUNT-STAMP";
    private static readonly string _sessionStamp = SessionStamp.Of(ACCOUNT_STAMP);

    public AuthServiceRenewalTests()
    {
        _userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(),
            null, null, null, null, null, null, null, null);
        _passwordHasher = Substitute.For<IPasswordHasher<AppUser>>();
        _authService = new AuthService(_userManager, _passwordHasher, _signInAttempts);
    }

    [Fact]
    public async Task StoreRefreshToken_AfterValidateRefreshToken_ReplacesOnlyTheValidatedHash()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);

        // Act
        var result = await _authService.StoreRefreshToken(1, "token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _signInAttempts.Renewals.Should().ContainSingle().Which.ReplacesRefreshTokenHash.Should().Be(VALIDATED_HASH);
    }

    [Fact]
    public async Task StoreRefreshToken_WithoutValidation_ReplacesAnyRefreshToken()
    {
        // Act
        var result = await _authService.StoreRefreshToken(1, "token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _signInAttempts.Renewals.Should().ContainSingle().Which.ReplacesRefreshTokenHash.Should().BeNull();
    }

    [Fact]
    public async Task StoreRefreshToken_ForAnotherUserThanTheValidatedOne_ReplacesAnyRefreshToken()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);

        // Act
        var result = await _authService.StoreRefreshToken(2, "token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _signInAttempts.Renewals.Should().ContainSingle().Which.ReplacesRefreshTokenHash.Should().BeNull();
    }

    [Fact]
    public async Task StoreRefreshToken_SessionChangedAfterValidation_ReturnsTheInvalidRefreshTokenResult()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);
        _signInAttempts.Renews = false;

        // Act
        var result = await _authService.StoreRefreshToken(1, "token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle()
            .Which.ErrorMessage.Should().Be("The supplied refresh token is invalid!");
    }

    [Fact]
    public async Task StoreRefreshToken_SecondStoreAfterARenewal_ReplacesAnyRefreshToken()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);
        await _authService.StoreRefreshToken(1, "token", _expireAt, _sessionStamp, CancellationToken.None);

        // Act
        var result = await _authService.StoreRefreshToken(1, "next-token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _signInAttempts.Renewals.Should().HaveCount(2);
        _signInAttempts.Renewals[1].ReplacesRefreshTokenHash.Should().BeNull();
    }

    [Fact]
    public async Task StoreRefreshToken_SecondStoreAfterARefusedRenewal_ReplacesAnyRefreshToken()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);
        _signInAttempts.Renews = false;
        await _authService.StoreRefreshToken(1, "token", _expireAt, _sessionStamp, CancellationToken.None);
        _signInAttempts.Renews = true;

        // Act
        var result = await _authService.StoreRefreshToken(1, "next-token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _signInAttempts.Renewals.Should().HaveCount(2);
        _signInAttempts.Renewals[1].ReplacesRefreshTokenHash.Should().BeNull();
    }

    [Fact]
    public async Task StoreRefreshToken_AfterValidateRefreshToken_StoresOnlyWhileTheValidatedRowStampHolds()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);
        _signInAttempts.SecurityStamp = "LATER-STAMP";

        // Act
        var result = await _authService.StoreRefreshToken(1, "token", _expireAt, _sessionStamp, CancellationToken.None);

        // Assert
        result.IsSuccess.Should().BeTrue();
        _signInAttempts.Renewals.Should().ContainSingle().Which.SecurityStamp.Should().Be(ACCOUNT_STAMP);
    }

    [Fact]
    public async Task StoreRefreshToken_SessionStampNotTheValidatedRows_ReturnsTheInvalidRefreshTokenResult()
    {
        // Arrange
        await ValidateCurrentRefreshTokenAsync(userId: 1);

        // Act
        var result = await _authService.StoreRefreshToken(
            1, "token", _expireAt, SessionStamp.Of("LATER-STAMP"), CancellationToken.None);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        _signInAttempts.Renewals.Should().BeEmpty();
    }

    /// <summary>Validates the current refresh token of an account whose stored hash is <see cref="VALIDATED_HASH"/>.</summary>
    private async Task ValidateCurrentRefreshTokenAsync(long userId)
    {
        var user = new AppUser
        {
            Id = userId,
            UserName = "email@example.com",
            Email = "email@example.com",
            SecurityStamp = ACCOUNT_STAMP,
            RefreshTokenHash = VALIDATED_HASH,
            RefreshTokenExpireAt = DateTime.UtcNow.AddDays(1)
        };
        _userManager.FindByIdAsync(userId.ToString()).Returns(user);
        _passwordHasher.VerifyHashedPassword(user, VALIDATED_HASH, CURRENT_REFRESH_TOKEN)
            .Returns(PasswordVerificationResult.Success);

        var validated = await _authService.ValidateRefreshToken(userId, CURRENT_REFRESH_TOKEN, CancellationToken.None);
        validated.IsSuccess.Should().BeTrue();
    }

    /// <summary>Keeps every renewal it receives; renews when <see cref="Renews"/> is set.</summary>
    private sealed class RenewingSignInAttempts : ISignInAttempts
    {
        public string? SecurityStamp { get; set; } = ACCOUNT_STAMP;

        public Task<string?> ReadSecurityStampAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult(SecurityStamp);

        public bool Renews { get; set; } = true;

        public List<SignInSession> Renewals { get; } = [];

        public bool IsLockedOut(AppUser user) => false;

        public Task RecordRefusedAsync(AppUser? user, bool passwordVerified) => Task.CompletedTask;

        public Task ResetAsync(long userId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> StoreSessionAsync(SignInSession session, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> RenewSessionAsync(SignInSession session, CancellationToken cancellationToken)
        {
            Renewals.Add(session);
            return Task.FromResult(Renews);
        }
    }
}
