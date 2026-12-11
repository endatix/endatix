using System.Text;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.Account;

/// <summary>
/// Changes and resets passwords. A successful change commits with its request for the password-changed email, which is
/// sent in the background.
/// </summary>
public class UserPasswordManageService(
    UserManager<AppUser> userManager,
    AppIdentityDbContext identityDbContext,
    AppDbContext appDbContext,
    IDateTimeProvider dateTimeProvider,
    ILogger<UserPasswordManageService> logger
    ) : IUserPasswordManageService
{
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

        // A malformed code is refused whatever the account is, so it is answered before the account is read.
        var code = TryDecodeResetCode(resetCode);
        if (code is null)
        {
            return InvalidResetCode();
        }

        var user = await userManager.FindByEmailAsync(email);
        if (user is null || !await userManager.IsEmailConfirmedAsync(user))
        {
            logger.LogWarning("User not found or email not confirmed for email: {Email}", SensitiveValue.Email(email));

            // The caller is anonymous: answer exactly as for a wrong code, and do the work a wrong code costs.
            await CheckCodeAgainstPlaceholderAsync(code);
            return InvalidResetCode();
        }

        IdentityResult result;
        try
        {
            // Check the code before the change opens its transaction and reloads the account, so a wrong code
            // costs what the unknown-account path costs and no more.
            if (!await VerifyCodeAsync(user, code))
            {
                return InvalidResetCode();
            }

            result = await ChangeWithEmailAsync(ResetWith(user.Id, code, newPassword), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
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
    private async Task CheckCodeAgainstPlaceholderAsync(string code)
    {
        try
        {
            await VerifyCodeAsync(new AppUser { Email = "placeholder@endatix.invalid" }, code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "The placeholder reset code check failed");
        }
    }

    private Task<bool> VerifyCodeAsync(AppUser user, string code) =>
        userManager.VerifyUserTokenAsync(
            user,
            userManager.Options.Tokens.PasswordResetTokenProvider,
            UserManager<AppUser>.ResetPasswordTokenPurpose,
            code);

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
            var changePasswordResult = await ChangeWithEmailAsync(
                new PasswordChange(appUser.Id, newPassword, account => userManager.ChangePasswordAsync(account, currentPassword, newPassword)),
                cancellationToken);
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
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to change password for user {UserId}", userId);
            return Result.Error("Failed to change password.");
        }

        return Result.Success(appUser.ToUserEntity());
    }

    /// <summary>
    /// Applies the change to the user and, when it succeeds, requests the password-changed email, both in one
    /// transaction: the email is asked for only when the new password commits.
    /// </summary>
    private Task<IdentityResult> ChangeWithEmailAsync(PasswordChange change, CancellationToken cancellationToken)
    {
        // Only the latest attempt's commit can have landed, so its stamp is the one a landed change replaced.
        string? stampBefore = null;
        return new IdentityAppTransaction(identityDbContext, appDbContext).RunAsync(
            new IdentityAppWork<IdentityResult>(
                () => ChangeAndRequestEmailAsync(change, stamp => stampBefore = stamp, cancellationToken),
                result => result.Succeeded,
                ct => LandedAsync(change, stampBefore, ct)),
            cancellationToken);
    }

    private async Task<IdentityResult> ChangeAndRequestEmailAsync(
        PasswordChange change,
        Action<string?> noteStamp,
        CancellationToken cancellationToken)
    {
        var user = await ReadAgainAsync(change.UserId, cancellationToken);
        if (user is null)
        {
            return IdentityResult.Failed();
        }

        noteStamp(user.SecurityStamp);
        var result = await RefreshSession.EndWithAsync(user, () => change.Apply(user));
        await (result.Succeeded ? RequestEmailAsync(user.Id, cancellationToken) : Task.CompletedTask);
        return result;
    }

    private PasswordChange ResetWith(long userId, string code, string newPassword) =>
        new PasswordChange(userId, newPassword, account => userManager.ResetPasswordAsync(account, code, newPassword));

    private Task RequestEmailAsync(long userId, CancellationToken cancellationToken) =>
        new AccountEmailRequests(appDbContext, dateTimeProvider)
            .RequestAsync(AccountEmailRequests.PasswordChanged, userId, cancellationToken);

    // A commit whose reply was lost has already changed the password, so a second attempt would find the reset code
    // or the current password no longer valid. The user then holds a new stamp and the new password.
    private async Task<ExecutionResult<IdentityResult>> LandedAsync(
        PasswordChange change,
        string? stampBefore,
        CancellationToken cancellationToken)
    {
        var user = await ReadAgainAsync(change.UserId, cancellationToken);
        var landed = user?.PasswordHash is not null
            && stampBefore is not null
            && user.SecurityStamp != stampBefore
            && userManager.PasswordHasher.VerifyHashedPassword(user, user.PasswordHash, change.NewPassword)
                != PasswordVerificationResult.Failed;
        identityDbContext.ChangeTracker.Clear();
        return new ExecutionResult<IdentityResult>(landed, landed ? IdentityResult.Success : IdentityResult.Failed());
    }

    // Every attempt reads the user afresh: a rolled back attempt leaves new stamps on the user it read.
    private ValueTask<AppUser?> ReadAgainAsync(long userId, CancellationToken cancellationToken)
    {
        identityDbContext.ChangeTracker.Clear();
        return identityDbContext.Users.FindAsync([userId], cancellationToken);
    }
}

/// <summary>A password change to apply to the user, and the password it sets.</summary>
internal sealed record PasswordChange(long UserId, string NewPassword, Func<AppUser, Task<IdentityResult>> Apply);
