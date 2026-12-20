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
        var hash = _dummyPasswordHash ?? passwordHasher.HashPassword(_dummyUser, Guid.NewGuid().ToString("N"));

        // Only the real hasher's output is kept: a substitute (a test mock) may return an empty or cheap hash,
        // and one kept here would make every later check skip the work it stands for.
        if (_dummyPasswordHash is null && passwordHasher is PasswordHasher<AppUser> && !string.IsNullOrEmpty(hash))
        {
            _dummyPasswordHash = hash;
        }

        passwordHasher.VerifyHashedPassword(_dummyUser, hash, password);

        return false;
    }
}
