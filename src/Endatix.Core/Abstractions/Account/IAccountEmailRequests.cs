namespace Endatix.Core.Abstractions.Account;

/// <summary>
/// Asks for an account email to be sent, without looking the account up. An anonymous caller names the address, so the
/// request path does the same work for every address, and the lookup, the token and the send happen later, where the
/// caller cannot see how long they take or whether they fail.
/// </summary>
public interface IAccountEmailRequests
{
    /// <summary>Asks for a password reset email to the address, if it belongs to a confirmed account.</summary>
    Task RequestPasswordResetAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>Asks for a verification email to the address, if it belongs to an account that is not yet verified.</summary>
    Task RequestVerificationAsync(string email, CancellationToken cancellationToken = default);
}
