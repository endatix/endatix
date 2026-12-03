using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions;

/// <summary>
/// Decides whether a user's session may continue: be renewed, or switch into or out of a tenant.
/// </summary>
public interface IAccountGate
{
    /// <summary>
    /// Decides whether a session may switch into or out of a tenant. Fails when the user is missing, locked by an
    /// administrator, or <paramref name="sessionStamp"/> is null or not the user's current one (a sign-out, lock, unlock
    /// or password change since the session began). A token issued before sessions carried a stamp renews first. On
    /// success returns the current session stamp, for the next token.
    /// </summary>
    Task<Result<string>> CanContinueAsync(long userId, string? sessionStamp, CancellationToken cancellationToken);

    /// <summary>
    /// Decides whether a session may be renewed, after its refresh token was checked. Fails as
    /// <see cref="CanContinueAsync"/> does, except that a null stamp, from a token issued before sessions carried one,
    /// passes: the refresh token it presented stands in for it. On success returns the current session stamp, for the
    /// next token.
    /// </summary>
    Task<Result<string>> CanRenewAsync(long userId, string? sessionStamp, CancellationToken cancellationToken);

    /// <summary>
    /// Decides whether a user who just proved their password may start a session: fails when the user is missing or
    /// locked by an administrator. On success returns the current session stamp, for the first token.
    /// </summary>
    Task<Result<string>> StartAsync(long userId, CancellationToken cancellationToken);
}
