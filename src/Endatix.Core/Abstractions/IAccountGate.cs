using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions;

/// <summary>
/// Decides whether a user's session may continue: be renewed, or switch into or out of a tenant.
/// </summary>
public interface IAccountGate
{
    /// <summary>
    /// Fails when the user is missing, locked by an administrator, signed out (no live refresh token), or
    /// <paramref name="sessionStamp"/> is not the user's current one (a lock, unlock or password change since the
    /// session began). A null stamp, from a token
    /// issued before sessions carried one, passes the stamp test. On success returns the current session stamp,
    /// for the next token.
    /// </summary>
    Task<Result<string>> CanContinueAsync(long userId, string? sessionStamp, CancellationToken cancellationToken);
}
