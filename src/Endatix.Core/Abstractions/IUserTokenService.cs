using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;

namespace Endatix.Core.Abstractions;

/// <summary>
/// Defines operations related to token management, including issuing and revoking tokens for users.
/// </summary>
public interface IUserTokenService
{
    /// <summary>
    /// Issues an access token for a session (tid + optional act). See ARCHITECTURE.md (JWT session).
    /// </summary>
    TokenDto IssueAccessToken(User forUser, AccessTokenIssueOptions options);

    /// <summary>
    /// Validates an access token and returns the user ID if the token is valid.
    /// </summary>
    Task<Result<long>> ValidateAccessTokenAsync(string accessToken, bool validateLifetime = true);

    /// <summary>
    /// Validates an access token and returns user id, tenant id, and optional actor id.
    /// </summary>
    Task<Result<AccessTokenSession>> ReadAccessTokenSessionAsync(string accessToken, bool validateLifetime = true);

    /// <summary>
    /// Ends every session of the specified user.
    /// </summary>
    /// <param name="forUser">The user whose sessions end.</param>
    /// <param name="sessionStamp">
    /// The caller's session stamp. When it is no longer the user's, the caller's session has already ended and nothing
    /// is written. Null, from a token issued before sessions carried one, ends the sessions.
    /// </param>
    /// <param name="cancellationToken">A cancellation token to monitor for cancellation requests.</param>
    /// <returns>Success with true when the sessions were ended, false when nothing was written.</returns>
    Task<Result<bool>> RevokeTokensAsync(User forUser, string? sessionStamp, CancellationToken cancellationToken = default);

    // /// <summary>
    // /// Issues a refresh token.
    // /// </summary>
    // /// <returns>A TokenDto representing the issued refresh token.</returns>
    TokenDto IssueRefreshToken();
}
