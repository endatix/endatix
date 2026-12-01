namespace Endatix.Infrastructure.Identity;

/// <summary>
/// The account lock rules, read from <c>LockoutEnd</c>. Two kinds of lock share that column:
/// a temporary lock after repeated wrong passwords (an end date minutes away) and an administrator's lock (no end date).
/// </summary>
internal static class AccountLock
{
    /// <summary>The first <c>LockoutEnd</c> that means an administrator's lock. A threshold, because PostgreSQL stores microseconds.</summary>
    internal static DateTimeOffset DeactivatedFrom { get; } = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Any lock in force: a temporary one or an administrator's. Sign-in refuses both.</summary>
    public static bool IsLockedOut(DateTimeOffset? lockoutEnd, DateTimeOffset now) => lockoutEnd > now;

    /// <summary>An administrator's lock, which has no end date.</summary>
    public static bool IsDeactivated(DateTimeOffset? lockoutEnd) => lockoutEnd >= DeactivatedFrom;
}
