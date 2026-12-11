using System.Text;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Account;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Infrastructure.Tests.Features.Account;

/// <summary>
/// The checks before a password change or reset touches the stores. What a change commits, and its email request, is
/// covered against a database by <c>PasswordChangedEmailRequestFlowTests</c>.
/// </summary>
public class UserPasswordManageServiceTests
{
    private readonly UserManager<AppUser> _userManager;
    private readonly ILogger<UserPasswordManageService> _logger;
    private readonly UserPasswordManageService _service;

    public UserPasswordManageServiceTests()
    {
        _userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(),
            null!, null!, null!, null!, null!, null!, null!, null!);
        _logger = Substitute.For<ILogger<UserPasswordManageService>>();
        _service = new UserPasswordManageService(
            _userManager,
            new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options),
            Substitute.For<AppDbContext>(),
            Substitute.For<IDateTimeProvider>(),
            _logger);
    }

    #region GeneratePasswordResetTokenAsync Tests

    [Fact]
    public async Task GeneratePasswordResetTokenAsync_WithValidEmailAndConfirmedUser_ReturnsSuccessWithToken()
    {
        // Arrange
        var email = "user@example.com";
        var user = new AppUser { Email = email, EmailConfirmed = true };
        var token = "valid-reset-token";

        _userManager.FindByEmailAsync(email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(true);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns(token);

        // Act
        var result = await _service.GeneratePasswordResetTokenAsync(email, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(token);

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.Received(1).IsEmailConfirmedAsync(user);
        await _userManager.Received(1).GeneratePasswordResetTokenAsync(user);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task GeneratePasswordResetTokenAsync_WithNullOrWhiteSpaceEmail_ReturnsInvalidResult(string? email)
    {
        // Act
        var result = await _service.GeneratePasswordResetTokenAsync(email!, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().Contain(v => v.ErrorMessage.Contains("Email is required"));

        await _userManager.DidNotReceive().FindByEmailAsync(Arg.Any<string>());
        await _userManager.DidNotReceive().IsEmailConfirmedAsync(Arg.Any<AppUser>());
        await _userManager.DidNotReceive().GeneratePasswordResetTokenAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task GeneratePasswordResetTokenAsync_WithNonExistentUser_ReturnsInvalidResult()
    {
        // Arrange
        var email = "nonexistent@example.com";
        AppUser? user = null;

        _userManager.FindByEmailAsync(email).Returns(user);

        // Act
        var result = await _service.GeneratePasswordResetTokenAsync(email, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().Contain(v => v.ErrorMessage.Contains("User not found"));

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.DidNotReceive().IsEmailConfirmedAsync(Arg.Any<AppUser>());
        await _userManager.DidNotReceive().GeneratePasswordResetTokenAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task GeneratePasswordResetTokenAsync_WithUnconfirmedEmail_ReturnsInvalidResult()
    {
        // Arrange
        var email = "user@example.com";
        var user = new AppUser { Email = email, EmailConfirmed = false };

        _userManager.FindByEmailAsync(email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(false);

        // Act
        var result = await _service.GeneratePasswordResetTokenAsync(email, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().Contain(v => v.ErrorMessage.Contains("User not found"));

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.Received(1).IsEmailConfirmedAsync(user);
        await _userManager.DidNotReceive().GeneratePasswordResetTokenAsync(Arg.Any<AppUser>());
    }

    [Fact]
    public async Task GeneratePasswordResetTokenAsync_WithConfirmedUserButTokenGenerationFails_ReturnsInvalidResult()
    {
        // Arrange
        var email = "user@example.com";
        var user = new AppUser { Email = email, EmailConfirmed = true };
        string token = null!;

        _userManager.FindByEmailAsync(email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(true);
        _userManager.GeneratePasswordResetTokenAsync(user).Returns(token);

        // Act
        var result = await _service.GeneratePasswordResetTokenAsync(email, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Error);
        result.Errors.Should().Contain("Failed to generate password reset token");

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.Received(1).IsEmailConfirmedAsync(user);
        await _userManager.Received(1).GeneratePasswordResetTokenAsync(user);
    }

    #endregion

    #region ResetPasswordAsync Tests

    [Theory]
    [InlineData(null, "code", "password")]
    [InlineData("email", null, "password")]
    [InlineData("email", "code", null)]
    [InlineData(null, null, null)]
    [InlineData("", "", "")]
    [InlineData("  ", "   ", "   ")]
    public async Task ResetPasswordAsync_WithNullOrEmptyInputs_ReturnsInvalidResult(string? email, string? resetCode, string? newPassword)
    {
        // Act
        var result = await _service.ResetPasswordAsync(email!, resetCode!, newPassword!, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        AssertInvalidResetAnswer(result);

        await _userManager.DidNotReceive().FindByEmailAsync(Arg.Any<string>());
        await _userManager.DidNotReceive().IsEmailConfirmedAsync(Arg.Any<AppUser>());
        await _userManager.DidNotReceive().ResetPasswordAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ResetPasswordAsync_WithNonExistentUser_AnswersAsForAWrongCodeAndChecksTheCodeAnyway()
    {
        // Arrange
        var email = "nonexistent@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "NewPassword123!";
        AppUser? user = null;

        _userManager.FindByEmailAsync(email).Returns(user);

        // Act
        var result = await _service.ResetPasswordAsync(email, resetCode, newPassword, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        AssertInvalidResetAnswer(result);

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.Received(1).VerifyUserTokenAsync(
            Arg.Any<AppUser>(), _userManager.Options.Tokens.PasswordResetTokenProvider, UserManager<AppUser>.ResetPasswordTokenPurpose, Arg.Any<string>());
        await _userManager.DidNotReceive().IsEmailConfirmedAsync(Arg.Any<AppUser>());
        await _userManager.DidNotReceive().ResetPasswordAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ResetPasswordAsync_WithNonExistentUserAndMalformedCode_AnswersAsForAWrongCodeWithoutCheckingTheCode()
    {
        // Arrange
        _userManager.FindByEmailAsync("nonexistent@example.com").Returns((AppUser?)null);

        // Act
        var result = await _service.ResetPasswordAsync("nonexistent@example.com", "not*base64*at*all", "NewPassword123!", TestContext.Current.CancellationToken);

        // Assert
        AssertInvalidResetAnswer(result);
        await _userManager.DidNotReceive().VerifyUserTokenAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ResetPasswordAsync_WhenThePlaceholderCodeCheckThrows_StillAnswersAsForAWrongCode()
    {
        // Arrange
        var resetCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("some-token"));
        _userManager.FindByEmailAsync("nonexistent@example.com").Returns((AppUser?)null);
        _userManager.VerifyUserTokenAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
            .ThrowsAsync(new InvalidOperationException("provider failed"));

        // Act
        var result = await _service.ResetPasswordAsync("nonexistent@example.com", resetCode, "NewPassword123!", TestContext.Current.CancellationToken);

        // Assert
        AssertInvalidResetAnswer(result);
    }

    [Fact]
    public async Task ResetPasswordAsync_WithWrongCodeForAConfirmedUser_AnswersAfterTheCodeCheckAloneWithoutTouchingThePassword()
    {
        // Arrange
        var user = new AppUser { Id = 7, Email = "user@example.com", EmailConfirmed = true };
        _userManager.FindByEmailAsync(user.Email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(true);
        _userManager.VerifyUserTokenAsync(user, Arg.Any<string>(), Arg.Any<string>(), "wrong-code").Returns(false);
        var resetCode = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("wrong-code"));

        // Act
        var result = await _service.ResetPasswordAsync(user.Email, resetCode, "NewPassword123!", TestContext.Current.CancellationToken);

        // Assert
        AssertInvalidResetAnswer(result);
        await _userManager.DidNotReceive().ResetPasswordAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ResetPasswordAsync_WithUnconfirmedEmail_AnswersAsForAWrongCode()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "NewPassword123!";
        var user = new AppUser { Email = email, EmailConfirmed = false };

        _userManager.FindByEmailAsync(email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(false);

        // Act
        var result = await _service.ResetPasswordAsync(email, resetCode, newPassword, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        AssertInvalidResetAnswer(result);

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.Received(1).IsEmailConfirmedAsync(user);
        await _userManager.DidNotReceive().ResetPasswordAsync(Arg.Any<AppUser>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ResetPasswordAsync_WithInvalidBase64ResetCode_StopsProcessingAndReturnsInvalidResult()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "invalid-base64-code!@#";
        var newPassword = "NewPassword123!";
        var user = new AppUser { Email = email, EmailConfirmed = true };

        _userManager.FindByEmailAsync(email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(true);

        // Act
        var result = await _service.ResetPasswordAsync(email, resetCode, newPassword, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle(v => v.ErrorMessage.Contains("Invalid reset code or token expired"));
        result.ValidationErrors.Should().ContainSingle(v => v.ErrorCode == "invalid_token");

        await _userManager.Received(1).FindByEmailAsync(email);
        await _userManager.Received(1).IsEmailConfirmedAsync(user);
        await _userManager.DidNotReceive().ResetPasswordAsync(user, Arg.Any<string>(), newPassword);
    }

    private static void AssertInvalidResetAnswer(Result<string> result)
    {
        result.Status.Should().Be(ResultStatus.Invalid);
        var error = result.ValidationErrors.Should().ContainSingle().Subject;
        error.ErrorMessage.Should().Be("Invalid reset code or token expired");
        error.ErrorCode.Should().Be("invalid_token");
        error.Identifier.Should().Be("reset_password");
    }

    #endregion

    #region ChangePasswordAsync Tests

    [Fact]
    public async Task ChangePasswordAsync_UserNotFound_ReturnsError()
    {
        // Arrange
        var requestedUser = new AppUser()
        {
            Id = 22_111_111_111_111_111,
            UserName = "test@example.com"
        };
        AppUser nullUser = null!;
        _userManager.FindByIdAsync(Arg.Any<string>()).Returns(nullUser);

        // Act
        var result = await _service.ChangePasswordAsync(requestedUser.Id, "currentPass", "newPass", TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().HaveCount(1);
        result.ValidationErrors.First().ErrorMessage.Should().Be("User not found");
    }

    [Fact]
    public async Task ChangePasswordAsync_EmptyCurrentPassword_ReturnsError()
    {
        // Arrange
        var user = new AppUser()
        {
            Id = 22_111_111_111_111_111,
            UserName = "test@example.com"
        };
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);

        // Act
        var result = await _service.ChangePasswordAsync(user.Id, "", "newPass", TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().HaveCount(1);
        result.ValidationErrors.First().ErrorMessage.Should().Be("The current password is required to set a new password. If the old password is forgotten, use password reset.");
    }

    [Fact]
    public async Task ChangePasswordAsync_EmptyNewPassword_ReturnsError()
    {
        // Arrange
        var user = new AppUser()
        {
            Id = 22_111_111_111_111_111,
            UserName = "test@example.com"
        };
        _userManager.FindByIdAsync(user.Id.ToString()).Returns(user);

        // Act
        var result = await _service.ChangePasswordAsync(user.Id, "currentPass", "", TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().HaveCount(1);
        result.ValidationErrors.First().ErrorMessage.Should().Be("The new password is required to change the password.");
    }

    #endregion

    #region Security and Privacy Tests

    [Fact]
    public async Task ResetPasswordAsync_WithNonExistentUser_DoesNotLeakUserExistence()
    {
        // Arrange
        var email = "nonexistent@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "NewPassword123!";
        AppUser? user = null;

        _userManager.FindByEmailAsync(email).Returns(user);

        // Act
        var result = await _service.ResetPasswordAsync(email, resetCode, newPassword, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        AssertInvalidResetAnswer(result);

        // Should not reveal whether user exists or not
        var disallowed = new[] { "User not found", "Email not confirmed", "Invalid input" };
        result.ValidationErrors
            .Select(ve => ve.ErrorMessage)
            .Should()
            .NotContain(disallowed);
    }

    [Fact]
    public async Task ResetPasswordAsync_WithUnconfirmedEmail_DoesNotLeakUserExistence()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "NewPassword123!";
        var user = new AppUser { Email = email, EmailConfirmed = false };

        _userManager.FindByEmailAsync(email).Returns(user);
        _userManager.IsEmailConfirmedAsync(user).Returns(false);

        // Act
        var result = await _service.ResetPasswordAsync(email, resetCode, newPassword, TestContext.Current.CancellationToken);

        // Assert
        result.Should().NotBeNull();
        AssertInvalidResetAnswer(result);

        // Should not reveal whether user exists or not
        var disallowed = new[] { "User not found", "Email not confirmed", "Invalid input" };
        result.ValidationErrors
            .Select(ve => ve.ErrorMessage)
            .Should()
            .NotContain(disallowed);
    }

    #endregion
}