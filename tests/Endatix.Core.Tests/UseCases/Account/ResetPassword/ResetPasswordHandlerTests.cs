using Endatix.Core.Abstractions.Account;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Account.ResetPassword;

namespace Endatix.Core.Tests.UseCases.Account.ResetPassword;

public class ResetPasswordHandlerTests
{
    private readonly IUserPasswordManageService _userPasswordManageService;
    private readonly ResetPasswordHandler _handler;

    public ResetPasswordHandlerTests()
    {
        _userPasswordManageService = Substitute.For<IUserPasswordManageService>();
        _handler = new ResetPasswordHandler(_userPasswordManageService);
    }

    [Fact]
    public async Task Handle_ValidResetRequest_ResetsPassword_ReturnsSuccessMessage()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "NewPassword123!";
        var request = new ResetPasswordCommand(email, resetCode, newPassword);

        _userPasswordManageService.ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>())
            .Returns(Result.Success("Password reset successfully"));

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be("Password changed successfully");

        await _userPasswordManageService.Received(1).ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_InvalidResultFromResetPassword_ReturnsInvalidResult()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "invalid-reset-code";
        var newPassword = "NewPassword123!";
        var request = new ResetPasswordCommand(email, resetCode, newPassword);
        var failureResult = Result.Invalid(new ValidationError("Invalid or expired reset code."));

        _userPasswordManageService.ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>())
            .Returns(failureResult);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().Contain(e => e.ErrorMessage == "Invalid or expired reset code.");

        await _userPasswordManageService.Received(1).ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ErrorResultFromResetPassword_ReturnsErrorResult()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "weak";
        var request = new ResetPasswordCommand(email, resetCode, newPassword);
        var failureResult = Result.Error("Could not reset password. Please try again or contact support.");

        _userPasswordManageService.ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>())
            .Returns(failureResult);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Error);
        result.Errors.Should().Contain("Could not reset password. Please try again or contact support.");

        await _userPasswordManageService.Received(1).ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SystemError_ReturnsFailureResult()
    {
        // Arrange
        var email = "user@example.com";
        var resetCode = "valid-reset-code";
        var newPassword = "NewPassword123!";
        var request = new ResetPasswordCommand(email, resetCode, newPassword);
        var failureResult = Result.Error("An unexpected error occurred.");

        _userPasswordManageService.ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>())
            .Returns(failureResult);

        // Act
        var result = await _handler.Handle(request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.Status.Should().Be(ResultStatus.Error);
        result.Errors.Should().Contain("An unexpected error occurred.");

        await _userPasswordManageService.Received(1).ResetPasswordAsync(email, resetCode, newPassword, Arg.Any<CancellationToken>());
    }
}
