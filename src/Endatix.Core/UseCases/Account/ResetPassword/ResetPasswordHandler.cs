using Endatix.Core.Abstractions.Account;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Account.ResetPassword;

/// <summary>
/// Resets a password with a reset code.
/// </summary>
/// <param name="userPasswordManageService">Resets the password and queues the password-changed email.</param>
public class ResetPasswordHandler(
    IUserPasswordManageService userPasswordManageService
) : ICommandHandler<ResetPasswordCommand, Result<string>>
{
    /// <summary>
    /// Resets the password; the password-changed email is sent in the background.
    /// </summary>
    public async Task<Result<string>> Handle(ResetPasswordCommand request, CancellationToken cancellationToken)
    {
        var result = await userPasswordManageService.ResetPasswordAsync(request.Email, request.ResetCode, request.NewPassword, cancellationToken);
        return result.IsSuccess ? Result.Success("Password changed successfully") : result;
    }
}
