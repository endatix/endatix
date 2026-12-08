using Microsoft.AspNetCore.Identity;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// Clears a user's refresh token in the same save as a change that ends their sessions, so a token from before
/// sessions carried a stamp has nothing left to renew with.
/// </summary>
internal static class RefreshSession
{
    /// <summary>
    /// Clears the refresh token on <paramref name="user"/>, then runs <paramref name="save"/>, an Identity call that
    /// saves the user. When the save fails or throws, the tracked user gets its refresh token back, so a later save in
    /// the same scope does not clear it.
    /// </summary>
    public static async Task<IdentityResult> EndWithAsync(AppUser user, Func<Task<IdentityResult>> save)
    {
        var (hash, expireAt) = (user.RefreshTokenHash, user.RefreshTokenExpireAt);
        user.RefreshTokenHash = null;
        user.RefreshTokenExpireAt = null;
        var saved = false;
        try
        {
            var result = await save();
            saved = result.Succeeded;
            return result;
        }
        finally
        {
            if (!saved)
            {
                user.RefreshTokenHash = hash;
                user.RefreshTokenExpireAt = expireAt;
            }
        }
    }
}
