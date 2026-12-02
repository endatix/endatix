using System.Linq.Expressions;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// The account lock rules, read from <c>LockoutEnd</c>. Two kinds of lock share that column:
/// a temporary lock after repeated wrong passwords (an end date minutes away) and an administrator's lock (no end date).
/// The expression forms are the same rules for database queries.
/// </summary>
internal static class AccountLock
{
    /// <summary>The first <c>LockoutEnd</c> that means an administrator's lock. A threshold, because PostgreSQL stores microseconds.</summary>
    internal static DateTimeOffset DeactivatedFrom { get; } = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>An account no administrator has locked. One under a temporary lock still qualifies.</summary>
    public static Expression<Func<AppUser, bool>> NotDeactivated { get; } =
        user => user.LockoutEnd == null || user.LockoutEnd < DeactivatedFrom;

    /// <summary>Any lock in force: a temporary one or an administrator's. Sign-in refuses both.</summary>
    public static bool IsLockedOut(DateTimeOffset? lockoutEnd, DateTimeOffset now) => lockoutEnd > now;

    /// <summary>An administrator's lock, which has no end date.</summary>
    public static bool IsDeactivated(DateTimeOffset? lockoutEnd) => lockoutEnd >= DeactivatedFrom;

    /// <summary>The query form of <see cref="IsLockedOut"/>: any lock in force at <paramref name="now"/>.</summary>
    public static Expression<Func<AppUser, bool>> LockedAt(DateTimeOffset now) =>
        user => user.LockoutEnd != null && user.LockoutEnd > now;

    /// <summary>No lock in force at <paramref name="now"/>.</summary>
    public static Expression<Func<AppUser, bool>> NotLockedAt(DateTimeOffset now) =>
        user => user.LockoutEnd == null || user.LockoutEnd <= now;
}
