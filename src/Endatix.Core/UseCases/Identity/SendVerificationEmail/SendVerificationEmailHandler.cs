using Endatix.Core.Abstractions.Account;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.SendVerificationEmail;

/// <summary>
/// Handles the request to send a verification email.
/// </summary>
public class SendVerificationEmailHandler(IAccountEmailRequests accountEmailRequests) : ICommandHandler<SendVerificationEmailCommand, Result>
{
    /// <summary>
    /// Handles the SendVerificationEmailCommand. The caller is anonymous, so the answer and the work behind it are the
    /// same for every address; whether an account exists and needs the email is settled after the answer.
    /// </summary>
    /// <param name="request">The SendVerificationEmailCommand containing the email address.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the work.</param>
    /// <returns>Success.</returns>
    public async Task<Result> Handle(SendVerificationEmailCommand request, CancellationToken cancellationToken)
    {
        await accountEmailRequests.RequestVerificationAsync(request.Email, cancellationToken);

        return Result.Success();
    }
}
