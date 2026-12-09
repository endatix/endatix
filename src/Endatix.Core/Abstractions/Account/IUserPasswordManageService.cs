using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions.Account;

/// <summary>
/// Defines operations related to user password management.
/// </summary>
public interface IUserPasswordManageService
{
    /// <summary>
    /// Generates a password reset token for the specified user.
    /// </summary>
    /// <param name="email">The email of the user to generate a password reset token for.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation if needed.</param>
    /// <returns>A Result containing the password reset token if successful.</returns>
    Task<Result<string>> GeneratePasswordResetTokenAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resets the password for the specified user. On success, a request for the password-changed email commits with
    /// the new password, and the email is sent in the background.
    /// </summary>
    /// <param name="email"></param>
    /// <param name="resetCode"></param>
    /// <param name="newPassword"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>A Result containing a message if successful, or an error if the operation fails.</returns>
    Task<Result<string>> ResetPasswordAsync(string email, string resetCode, string newPassword, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the password for the specified user. On success, a request for the password-changed email commits with
    /// the new password, and the email is sent in the background.
    /// </summary>
    /// <param name="userId">The ID of the user to change the password for.</param>
    /// <param name="currentPassword">The current password of the user.</param>
    /// <param name="newPassword">The new password to set for the user.</param>
    /// <param name="cancellationToken">A cancellation token to cancel the operation if needed.</param>
    /// <returns>A Result containing the updated user if successful, or an error if the operation fails.</returns>
    Task<Result<User>> ChangePasswordAsync(long userId, string currentPassword, string newPassword, CancellationToken cancellationToken = default);
}