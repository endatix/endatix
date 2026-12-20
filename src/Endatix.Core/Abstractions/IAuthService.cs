using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions;

/// <summary>
/// Defines the interface for authentication services.
/// </summary>
public interface IAuthService
{
    /// <summary>
    /// Validates user credentials without persisting session state.
    /// </summary>
    /// <param name="email">The email of the user.</param>
    /// <param name="password">The password of the user.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the validation result.</returns>
    Task<Result<User>> ValidateCredentials(string email, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Persists login session state for an already authenticated user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="refreshToken">The refresh token to store.</param>
    /// <param name="refreshTokenExpireAt">The expiration date and time of the refresh token.</param>
    /// <param name="sessionStamp">The session stamp <see cref="IAccountGate.StartAsync"/> returned for this session.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// Invalid, storing nothing, when the account changed after <see cref="ValidateCredentials"/> checked it or no
    /// longer holds <paramref name="sessionStamp"/>.
    /// </returns>
    Task<Result> PersistLoginSessionAsync(
        long userId,
        string refreshToken,
        DateTime refreshTokenExpireAt,
        string sessionStamp,
        CancellationToken cancellationToken);

    /// <summary>
    /// Validates a refresh token for a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="refreshToken">The refresh token to validate.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the validation result.</returns>
    Task<Result<User>> ValidateRefreshToken(long userId, string refreshToken, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a refresh token for a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="token">The refresh token to store.</param>
    /// <param name="expireAt">The expiration date and time of the token.</param>
    /// <param name="sessionStamp">The session stamp <see cref="IAccountGate"/> returned for this session.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// Stores nothing when the account no longer holds <paramref name="sessionStamp"/>, or changed after
    /// <see cref="ValidateRefreshToken"/> checked it: Invalid on renewal, Unauthorized otherwise.
    /// </returns>
    Task<Result> StoreRefreshToken(
        long userId,
        string token,
        DateTime expireAt,
        string sessionStamp,
        CancellationToken cancellationToken);
}
