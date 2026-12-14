using Endatix.Core.Entities.Identity;

namespace Endatix.Core.Abstractions;

/// <summary>
/// Provides access to the current user context.
/// </summary>
public interface IUserContext
{
    /// <summary>
    /// Returns true if the current user is anonymous (not authenticated).
    /// </summary>
    bool IsAnonymous { get; }

    /// <summary>
    /// Returns true if the current user is authenticated.
    /// </summary>
    bool IsAuthenticated { get; }

    /// <summary>
    /// Gets the current user, or null if not authenticated.
    /// </summary>
    User? GetCurrentUser();

    /// <summary>
    /// Gets the current user's ID, or null if not authenticated.
    /// </summary>
    string? GetCurrentUserId();

    /// <summary>
    /// Actor user id when the session was issued via assume-tenant; otherwise null.
    /// </summary>
    long? GetActorUserId();

    /// <summary>Gets the session stamp of the current access token, or null when the token carries none.</summary>
    string? GetSessionStamp();

    /// <summary>Whether the session presents an actor, including one that cannot be resolved.</summary>
    bool HasActorClaim => GetActorUserId().HasValue;
}
