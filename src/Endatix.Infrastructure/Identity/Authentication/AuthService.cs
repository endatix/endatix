using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Microsoft.AspNetCore.Identity;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// Provides authentication services based on ASP.NET Core Identity.
/// </summary>  
internal sealed class AuthService(
    UserManager<AppUser> userManager,
    IPasswordHasher<AppUser> passwordHasher,
    ISignInAttempts signInAttempts) : IAuthService
{
    private readonly UserManager<AppUser> _userManager = userManager;
    private readonly IPasswordHasher<AppUser> _passwordHasher = passwordHasher;

    public static readonly string INVALID_CREDENTIALS_ERROR_MESSAGE = "The supplied credentials are invalid";

    private const string INVALID_REFRESH_TOKEN_ERROR_MESSAGE = "The supplied refresh token is invalid!";

    /// <summary>
    /// The stored refresh token hash the last successful <see cref="ValidateRefreshToken"/> checked. The service is
    /// scoped per request and renewal validates before it stores, so <see cref="StoreRefreshToken"/> stores the new
    /// token only over this one, then clears it. Assuming and leaving a tenant validate none, so they store
    /// unconditionally.
    /// </summary>
    private (long UserId, string Hash)? _validatedRefreshToken;

    /// <summary>
    /// Placeholder used only to burn the same password-hashing work when no account matched.
    /// </summary>
    private static readonly AppUser DummyUser = new() { Email = "dummy@endatix.invalid" };

    /// <summary>
    /// Throwaway hash (from a random GUID, never a real credential), computed once.
    /// A benign race just recomputes an equivalent hash, so no locking is needed.
    /// </summary>
    private static string? _dummyPasswordHash;

    /// <inheritdoc/>
    public async Task<Result<User>> ValidateCredentials(string email, string password, CancellationToken cancellationToken)
    {
        Guard.Against.NullOrEmpty(email);
        Guard.Against.NullOrEmpty(password);

        var user = await _userManager.FindByEmailAsync(email);

        // OWASP A07: run the password KDF on every path. Returning early for an unknown or
        // unconfirmed account skips the hash and answers measurably faster, which lets an
        // attacker enumerate accounts by response time even though the payloads are identical.
        var passwordVerified = user is null
            ? BurnPasswordHashingWork(_passwordHasher, password)
            : await _userManager.CheckPasswordAsync(user, password);

        if (user is null || !user.EmailConfirmed || signInAttempts.IsLockedOut(user) || !passwordVerified)
        {
            await signInAttempts.RecordRefusedAsync(user, passwordVerified);
            return Result.Invalid(new ValidationError(INVALID_CREDENTIALS_ERROR_MESSAGE));
        }

        await signInAttempts.ResetAsync(user.Id, cancellationToken);
        // Keep the loaded row in step, so a later save of it in this request does not write the old count back.
        user.AccessFailedCount = 0;

        return Result.Success(user.ToUserEntity());
    }

    /// <summary>
    /// Verifies the supplied password against a throwaway hash so the unknown-account path
    /// costs the same as a real verification. Always returns false.
    /// </summary>
    private static bool BurnPasswordHashingWork(IPasswordHasher<AppUser> passwordHasher, string password)
    {
        _dummyPasswordHash ??= passwordHasher.HashPassword(DummyUser, Guid.NewGuid().ToString("N"));
        passwordHasher.VerifyHashedPassword(DummyUser, _dummyPasswordHash, password);

        return false;
    }

    /// <inheritdoc/>
    public async Task<Result> PersistLoginSessionAsync(
        long userId,
        string refreshToken,
        DateTime refreshTokenExpireAt,
        CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(userId);
        Guard.Against.NullOrEmpty(refreshToken);

        // One statement, so parallel sign-ins to one account never conflict.
        var stored = await signInAttempts.StoreSessionAsync(
            new SignInSession(userId, HashRefreshToken(userId, refreshToken), refreshTokenExpireAt), cancellationToken);

        return stored ? Result.Success() : Result.Error("Failed to persist login session.");
    }

    /// <inheritdoc/>
    public async Task<Result<User>> ValidateRefreshToken(long userId, string refreshToken, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(userId);
        Guard.Against.NullOrEmpty(refreshToken);

        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null || user.RefreshTokenHash is null || user.RefreshTokenExpireAt is null)
        {
            return Result.Invalid(new ValidationError("Invalid input"));
        }

        var verificationResult = _passwordHasher.VerifyHashedPassword(user, user.RefreshTokenHash, refreshToken);
        if (verificationResult != PasswordVerificationResult.Success || user.RefreshTokenExpireAt < DateTime.UtcNow)
        {
            return Result.Invalid(new ValidationError(INVALID_REFRESH_TOKEN_ERROR_MESSAGE));
        }

        _validatedRefreshToken = (userId, user.RefreshTokenHash);
        return Result.Success(user.ToUserEntity());
    }

    /// <inheritdoc/>
    public async Task<Result> StoreRefreshToken(long userId, string token, DateTime expireAt, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(userId);
        Guard.Against.NullOrEmpty(token);

        var replaces = _validatedRefreshToken is { } validated && validated.UserId == userId ? validated.Hash : null;
        // One validation guards one store: a later store in this request is unconditional, as assume and exit are.
        _validatedRefreshToken = null;
        var stored = await signInAttempts.RenewSessionAsync(
            new SignInSession(userId, HashRefreshToken(userId, token), expireAt, replaces), cancellationToken);

        if (stored)
        {
            return Result.Success();
        }

        // A renewal whose refresh token changed after it was checked answers like a wrong refresh token.
        return Result.Invalid(new ValidationError(replaces is null ? "Invalid user" : INVALID_REFRESH_TOKEN_ERROR_MESSAGE));
    }

    /// <summary>
    /// Hashes against a user that carries only its id: the default hasher takes nothing from the user, and renewal
    /// verifies against the loaded one. The sign-in integration tests verify a stored token that way.
    /// </summary>
    private string HashRefreshToken(long userId, string refreshToken) =>
        _passwordHasher.HashPassword(new AppUser { Id = userId }, refreshToken);
}
