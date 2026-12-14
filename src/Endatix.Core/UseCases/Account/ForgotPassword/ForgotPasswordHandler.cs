using Endatix.Core.Abstractions.Account;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Account.ForgotPassword;

public class ForgotPasswordHandler(
    IAccountEmailRequests accountEmailRequests
) : ICommandHandler<ForgotPasswordCommand, Result<string>>
{
    public const string GENERAL_SUCCESS_MESSAGE = "Thank you. If an account exists with this email, you will receive an email with instructions to reset your password.";

    public async Task<Result<string>> Handle(ForgotPasswordCommand request, CancellationToken cancellationToken)
    {
        // The caller is anonymous, so the answer and the work behind it are the same for every address. Whether an
        // account exists, and whether its email goes out, is settled after the answer.
        await accountEmailRequests.RequestPasswordResetAsync(request.Email, cancellationToken);

        return Result.Success(GENERAL_SUCCESS_MESSAGE);
    }
}
