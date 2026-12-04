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
    /// The account row the last successful <see cref="ValidateCredentials"/> or <see cref="ValidateRefreshToken"/>
    /// checked. The service is scoped per request and both validate before they store, so the session is stored only
    /// while the account still holds the stamp read here, and a renewal only over the refresh token hash read here; an
    /// account change after the check stores nothing. One check guards one store. Assuming and leaving a tenant check
    /// no row here, so they read the stamp when they store and replace any refresh token.
    /// </summary>
    private CheckedAccount? _checkedAccount;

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
        // Keep the loaded row in step for a later save. Its stamp is read after the check, which a rehash changes.
        user.AccessFailedCount = 0;
        _checkedAccount = new CheckedAccount(user.Id, user.SecurityStamp);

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
        string sessionStamp,
        CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(userId);
        Guard.Against.NullOrEmpty(refreshToken);
        Guard.Against.NullOrEmpty(sessionStamp);

        var account = await TakeCheckedAccountAsync(userId, cancellationToken);
        // One statement, so parallel sign-ins to one account never conflict.
        var stored = SessionStamp.Matches(sessionStamp, account.SecurityStamp) && await signInAttempts.StoreSessionAsync(
            new SignInSession(userId, HashRefreshToken(userId, refreshToken), refreshTokenExpireAt, account.SecurityStamp),
            cancellationToken);

        return stored ? Result.Success() : Result.Invalid(new ValidationError(INVALID_CREDENTIALS_ERROR_MESSAGE));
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

        _checkedAccount = new CheckedAccount(userId, user.SecurityStamp, user.RefreshTokenHash);
        return Result.Success(user.ToUserEntity());
    }

    /// <inheritdoc/>
    public async Task<Result> StoreRefreshToken(
        long userId, string token, DateTime expireAt, string sessionStamp, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(userId);
        Guard.Against.NullOrEmpty(token);
        Guard.Against.NullOrEmpty(sessionStamp);

        var account = await TakeCheckedAccountAsync(userId, cancellationToken);
        var stored = SessionStamp.Matches(sessionStamp, account.SecurityStamp) && await signInAttempts.RenewSessionAsync(
            new SignInSession(userId, HashRefreshToken(userId, token), expireAt, account.SecurityStamp, account.RefreshTokenHash),
            cancellationToken);

        // A renewal whose session changed after it was checked answers like a wrong refresh token; assume and exit
        // answer like a session that cannot continue.
        var refusal = account.RefreshTokenHash is null
            ? Result.Unauthorized()
            : Result.Invalid(new ValidationError(INVALID_REFRESH_TOKEN_ERROR_MESSAGE));
        return stored ? Result.Success() : refusal;
    }

    /// <summary>The row this request checked for <paramref name="userId"/>, else the account's current stamp alone.</summary>
    private async Task<CheckedAccount> TakeCheckedAccountAsync(long userId, CancellationToken cancellationToken)
    {
        var checkedAccount = _checkedAccount;
        _checkedAccount = null;
        return checkedAccount?.UserId == userId
            ? checkedAccount
            : new CheckedAccount(userId, await signInAttempts.ReadSecurityStampAsync(userId, cancellationToken));
    }

    /// <summary>
    /// Hashes against a user that carries only its id: the default hasher takes nothing from the user, and renewal
    /// verifies against the loaded one. The sign-in integration tests verify a stored token that way.
    /// </summary>
    private string HashRefreshToken(long userId, string refreshToken) =>
        _passwordHasher.HashPassword(new AppUser { Id = userId }, refreshToken);

    /// <summary>An account row as a check read it: its stamp, and on renewal the refresh token hash it verified.</summary>
    private sealed record CheckedAccount(long UserId, string? SecurityStamp, string? RefreshTokenHash = null);
}
