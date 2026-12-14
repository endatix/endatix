namespace Endatix.Infrastructure.Identity;

/// <summary>
/// The account rule every use of a session applies, from the user row alone: renewal and switching tenants
/// (<see cref="Authentication.AccountGate"/>) and each request (the authorization data built on a cache miss).
/// </summary>
internal static class SessionRefusal
{
    /// <summary>
    /// Why the session may not continue, or null when it may: the user is locked by an administrator, or the session's
    /// stamp is not the user's current one (a lock, unlock or password change since the session began).
    /// </summary>
    public static string? Reason(DateTimeOffset? lockoutEnd, string? securityStamp, string? sessionStamp)
    {
        if (AccountLock.IsDeactivated(lockoutEnd))
        {
            return "locked by an administrator";
        }

        return SessionStamp.Matches(sessionStamp, securityStamp) ? null : "session ended";
    }
}
