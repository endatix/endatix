using System.Text;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.Account;

public class UserPasswordManageService(
    UserManager<AppUser> userManager,
    ILogger<UserPasswordManageService> logger
    ) : IUserPasswordManageService
{
    /// <summary>An account no reset code was ever issued for, only used to spend the cost of checking one.</summary>
    private static readonly AppUser _placeholderAccount = new() { Email = "placeholder@endatix.invalid" };

    /// <inheritdoc />
    public async Task<Result<string>> GeneratePasswordResetTokenAsync(string email, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return Result.Invalid(new ValidationError("Email is required"));
        }

        var user = await userManager.FindByEmailAsync(email);
        if (user is not null && await userManager.IsEmailConfirmedAsync(user))
        {
            var token = await userManager.GeneratePasswordResetTokenAsync(user);
            return token is not null ?
                Result.Success(token) :
                Result.Error("Failed to generate password reset token");
        }

        return Result.Invalid(new ValidationError("User not found"));
    }

    /// <inheritdoc />
    public async Task<Result<string>> ResetPasswordAsync(string email, string resetCode, string newPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(resetCode) || string.IsNullOrWhiteSpace(newPassword))
        {
            return InvalidResetCode();
        }

        var code = TryDecodeResetCode(resetCode);
        var user = await userManager.FindByEmailAsync(email);
        if (user is null || !await userManager.IsEmailConfirmedAsync(user))
        {
            logger.LogWarning("User not found or email not confirmed for email: {Email}", SensitiveValue.Email(email));

            // The caller is anonymous: answer exactly as for a wrong code, and do the work a wrong code costs.
            await CheckCodeAgainstPlaceholderAsync(code);
            return InvalidResetCode();
        }

        if (code is null)
        {
            return InvalidResetCode();
        }

        IdentityResult result;
        try
        {
            result = await RefreshSession.EndWithAsync(user, () => userManager.ResetPasswordAsync(user, code, newPassword));
        }
        catch (FormatException)
        {
            result = IdentityResult.Failed();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while resetting the password for user {Email}", SensitiveValue.Email(email));

            return Result.Error("Could not reset password. Please try again or contact support.");
        }

        return result.Succeeded ? Result.Success("Password reset successfully") : InvalidResetCode();
    }

    /// <summary>
    /// The one answer for every reset the caller cannot complete: unknown account, unconfirmed account, malformed code,
    /// wrong or expired code. Anonymous callers must not be able to tell these apart, so build the answer here only.
    /// </summary>
    private static Result<string> InvalidResetCode() => Result.Invalid(new ValidationError(
        errorMessage: "Invalid reset code or token expired",
        errorCode: "invalid_token",
        severity: ValidationSeverity.Error,
        identifier: "reset_password"));

    private static string? TryDecodeResetCode(string resetCode)
    {
        try
        {
            return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(resetCode));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs the token check an existing account's reset runs before it touches the password, against an account no
    /// token was issued for, so the unknown-account path costs what the wrong-code path costs. The outcome is discarded.
    /// </summary>
    private async Task CheckCodeAgainstPlaceholderAsync(string? code)
    {
        if (code is null)
        {
            return;
        }

        try
        {
            await userManager.VerifyUserTokenAsync(
                _placeholderAccount,
                userManager.Options.Tokens.PasswordResetTokenProvider,
                UserManager<AppUser>.ResetPasswordTokenPurpose,
                code);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "The placeholder reset code check failed");
        }
    }

    /// <inheritdoc />
    public async Task<Result<User>> ChangePasswordAsync(long userId, string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(currentPassword))
        {
            return Result.Invalid(new ValidationError("The current password is required to set a new password. If the old password is forgotten, use password reset."));
        }

        if (string.IsNullOrEmpty(newPassword))
        {
            return Result.Invalid(new ValidationError("The new password is required to change the password."));
        }

        var appUser = await userManager.FindByIdAsync(userId.ToString());
        if (appUser == null)
        {
            return Result.Invalid(new ValidationError("User not found"));
        }

        try
        {
            var changePasswordResult = await RefreshSession.EndWithAsync(
                appUser,
                () => userManager.ChangePasswordAsync(appUser, currentPassword, newPassword));
            if (!changePasswordResult.Succeeded)
            {
                return Result.Invalid(changePasswordResult.Errors.Select(e => new ValidationError(e.Description)
                {
                    Identifier = "change_password",
                    ErrorCode = e.Code,
                    Severity = ValidationSeverity.Error
                }));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to change password for user {UserId}", userId);
            return Result.Error("Failed to change password.");
        }

        return Result.Success(appUser.ToUserEntity());
    }
}
