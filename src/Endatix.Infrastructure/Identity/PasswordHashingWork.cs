using Endatix.Core.Entities.Identity;
using Microsoft.AspNetCore.Identity;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// Burns the cost of one password hash on a path that has no real password check to do. An anonymous
/// endpoint that hashes only for some accounts answers measurably slower for them, so the answer
/// alone would tell a caller which accounts exist.
/// </summary>
internal static class PasswordHashingWork
{
    /// <summary>
    /// Placeholder account the throwaway hash is made for.
    /// </summary>
    private static readonly AppUser _dummyUser = new() { Email = "dummy@endatix.invalid" };

    /// <summary>
    /// Throwaway hash (from a random GUID, never a real credential), computed once.
    /// A benign race just recomputes an equivalent hash, so no locking is needed.
    /// </summary>
    private static string? _dummyPasswordHash;

    /// <summary>
    /// Verifies <paramref name="password"/> against a throwaway hash, which costs what a real
    /// verification costs. Always returns false.
    /// </summary>
    public static bool Burn(IPasswordHasher<AppUser> passwordHasher, string password)
    {
        _dummyPasswordHash ??= passwordHasher.HashPassword(_dummyUser, Guid.NewGuid().ToString("N"));
        passwordHasher.VerifyHashedPassword(_dummyUser, _dummyPasswordHash, password);

        return false;
    }
}
