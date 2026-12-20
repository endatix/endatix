using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Identity.Authorization.Data;

/// <summary>
/// Provides authorization data for a user using a specific data source.
/// </summary>
public interface IAuthorizationDataProvider
{
    /// <summary>
    /// Gets authorization data for a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="tenantId">The tenant scope to resolve authorization for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="actorUserId">Assume-tenant actor user id from the <c>act</c> claim; null for membership sessions.</param>
    /// <param name="sessionStamp">The token's session stamp; null for a token issued before sessions carried one.</param>
    /// <returns>
    /// The authorization data for the user; <see cref="AuthorizationData.ForRefusedAccount"/> when the account may no
    /// longer use the session.
    /// </returns>
    Task<Result<AuthorizationData>> GetAuthorizationDataAsync(
        long userId,
        long tenantId,
        CancellationToken cancellationToken,
        long? actorUserId = null,
        string? sessionStamp = null);
}

