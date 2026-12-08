using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// Implements the <see cref="IUserTokenService" /> interface to manage JWT tokens for users.
/// </summary>
internal sealed class JwtTokenService : IUserTokenService
{
    private const int JWT_CLOCK_SKEW_IN_SECONDS = 15;

    private readonly EndatixJwtOptions _endatixJwtOptions;
    private readonly IAuthSchemeSelector _authSchemeSelector;
    private readonly ILogger<JwtTokenService> _logger;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly IDateTimeProvider _dateTimeProvider;

    /// <summary>
    /// Initializes a new instance of the JwtTokenService class with the specified JWT options.
    /// </summary>
    /// <param name="endatixJwtOptions">The EndatixJwt options.</param>
    /// <param name="configuration">The configuration to check for JwtOptions presence.</param>
    /// <param name="logger"></param>
    /// <param name="authSchemeSelector"></param>
    /// <param name="identityDbContext">The identity store that holds the refresh token.</param>
    /// <param name="dateTimeProvider">The clock a token's age is read against.</param>
    public JwtTokenService(IOptions<EndatixJwtOptions> endatixJwtOptions, IConfiguration configuration, ILogger<JwtTokenService> logger, IAuthSchemeSelector authSchemeSelector, AppIdentityDbContext identityDbContext, IDateTimeProvider dateTimeProvider)
    {
        _identityDbContext = identityDbContext;
        _dateTimeProvider = dateTimeProvider;
        _endatixJwtOptions = endatixJwtOptions.Value;
        _authSchemeSelector = authSchemeSelector;
        _logger = logger;

        // Legacy Endatix:Jwt config → EndatixJwtOptions until hosts migrate; keep JwtOptions/JwtOptionsMapper.
#pragma warning disable CS0618 // Intentional callers of obsolete JwtOptions/JwtOptionsMapper for config compatibility
        var jwtOptionsSection = configuration.GetSection(JwtOptions.SECTION_NAME);
        if (jwtOptionsSection.Exists() && jwtOptionsSection.Get<JwtOptions>() is JwtOptions legacyJwtOptions)
        {
            logger.LogWarning("JwtOptions are depreciated. Move the configuration to Endatix:Auth:EndatixJwt. Applying mapping of old values to EndatixJwtOptions.");
            _endatixJwtOptions = JwtOptionsMapper.Map(legacyJwtOptions, _endatixJwtOptions);
        }
#pragma warning restore CS0618

        // Validate EndatixJwt Options options to ensure they are correctly configured
        Guard.Against.NullOrEmpty(_endatixJwtOptions.SigningKey, message: "Signing key cannot be empty. Please check your appSettings.");
        Guard.Against.NullOrEmpty(_endatixJwtOptions.Issuer, message: "Issuer cannot be empty. Please check your appSettings");
        Guard.Against.NullOrEmpty(_endatixJwtOptions.Audiences, message: "You need at least one audience in your appSettings.");
        Guard.Against.NegativeOrZero(_endatixJwtOptions.AccessExpiryInMinutes, message: "Access Token expiration must be positive number representing minutes for access token lifetime");
        Guard.Against.NegativeOrZero(_endatixJwtOptions.RefreshExpiryInDays, message: "Refresh Token expiration must be positive number representing days for refresh token lifetime");
    }

    /// <inheritdoc />
    public TokenDto IssueAccessToken(User forUser, AccessTokenIssueOptions options)
    {
        Guard.Against.Null(forUser);
        Guard.Against.Null(options);
        Guard.Against.NegativeOrZero(options.TenantId);
        Guard.Against.NullOrEmpty(options.SessionStamp);

        var secret = _endatixJwtOptions.SigningKey;
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var forAudience = string.IsNullOrEmpty(options.Audience)
            ? _endatixJwtOptions.Audiences[0]
            : options.Audience;

        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);
        var claims = SessionClaims(forUser, options);
        var expiryMinutes = options.AccessExpiryMinutes ?? _endatixJwtOptions.AccessExpiryInMinutes;
        Guard.Against.NegativeOrZero(expiryMinutes);

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(expiryMinutes),
            SigningCredentials = credentials,
            Issuer = _endatixJwtOptions.Issuer,
            Audience = forAudience
        };

        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(tokenDescriptor);

        return new TokenDto(handler.WriteToken(token), token.ValidTo);
    }

    private static List<Claim> SessionClaims(User forUser, AccessTokenIssueOptions options)
    {
        List<Claim> claims =
        [
            new Claim(JwtRegisteredClaimNames.Sub, forUser.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()),
            new Claim(JwtRegisteredClaimNames.Email, forUser.Email.ToString()),
            new Claim(JwtRegisteredClaimNames.EmailVerified, forUser.IsVerified ? "true" : "false"),
            new Claim(ClaimNames.TenantId, options.TenantId.ToString()),
            new Claim(ClaimNames.SessionStamp, options.SessionStamp)
        ];

        if (options.ActorUserId is long actorUserId)
        {
            Guard.Against.NegativeOrZero(actorUserId);
            claims.Add(new Claim(ClaimNames.Actor, actorUserId.ToString()));
        }

        return claims;
    }

    public async Task<Result<long>> ValidateAccessTokenAsync(string accessToken, bool validateLifetime = true)
    {
        var sessionResult = await ReadAccessTokenSessionAsync(accessToken, validateLifetime);
        if (sessionResult.IsInvalid())
        {
            return Result.Invalid(sessionResult.ValidationErrors);
        }

        if (!sessionResult.IsSuccess)
        {
            return Result.Error();
        }

        return Result.Success(sessionResult.Value.UserId);
    }

    /// <inheritdoc />
    public async Task<Result<AccessTokenSession>> ReadAccessTokenSessionAsync(string accessToken, bool validateLifetime = true)
    {
        var selectedScheme = _authSchemeSelector.SelectScheme(accessToken);
        if (selectedScheme != AuthSchemes.EndatixJwt)
        {
            _logger.LogWarning("Attempted to validate access token with scheme: {SelectedScheme}. Only Endatix JWT tokens are supported.", selectedScheme);
            return Result.Invalid(new ValidationError($"Token validation not supported for scheme: {selectedScheme}."));
        }

        var validationParameters = new TokenValidationParameters
        {
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_endatixJwtOptions.SigningKey)),
            ValidIssuer = _endatixJwtOptions.Issuer,
            ValidAudiences = _endatixJwtOptions.Audiences,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = validateLifetime,
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromSeconds(JWT_CLOCK_SKEW_IN_SECONDS)
        };

        var tokenHandler = new JwtSecurityTokenHandler();
        var result = await tokenHandler.ValidateTokenAsync(accessToken, validationParameters);
        if (!result.IsValid)
        {
            // Do not echo JWT validator diagnostics (issuer/audience/lifetime/key) on this
            // anonymous-reachable path. Log the exception; clients get a static message.
            if (result.Exception is not null)
            {
                _logger.LogWarning(result.Exception, "Access token validation failed");
            }

            return Result.Invalid(new ValidationError("Invalid access token"));
        }

        var validatedJwtToken = (JwtSecurityToken)result.SecurityToken;
        if (!long.TryParse(validatedJwtToken.Subject, out var userId))
        {
            return Result.Invalid(new ValidationError("Invalid user ID"));
        }

        var tenantClaim = validatedJwtToken.Claims.FirstOrDefault(claim => claim.Type == ClaimNames.TenantId);
        if (tenantClaim is null || !long.TryParse(tenantClaim.Value, out var tenantId) || tenantId <= 0)
        {
            return Result.Invalid(new ValidationError("Invalid tenant ID"));
        }

        long? actorUserId = null;
        var actorClaim = validatedJwtToken.Claims.FirstOrDefault(claim => claim.Type == ClaimNames.Actor);
        if (actorClaim is not null)
        {
            if (!long.TryParse(actorClaim.Value, out var parsedActor) || parsedActor <= 0)
            {
                return Result.Invalid(new ValidationError("Invalid actor ID"));
            }

            actorUserId = parsedActor;
        }

        var sessionStamp = validatedJwtToken.Claims.FirstOrDefault(claim => claim.Type == ClaimNames.SessionStamp)?.Value;
        if (sessionStamp is null && IsPastRefreshLifetime(validatedJwtToken.IssuedAt))
        {
            return Result.Invalid(new ValidationError("Invalid access token"));
        }

        return Result.Success(new AccessTokenSession(userId, tenantId, actorUserId, sessionStamp));
    }

    /// <summary>
    /// A token from before sessions carried a stamp lives no longer than the refresh token it came with. A missing
    /// issue time reads as <see cref="DateTime.MinValue"/>, so it is past too.
    /// </summary>
    private bool IsPastRefreshLifetime(DateTime issuedAt) =>
        issuedAt < _dateTimeProvider.UtcNow.UtcDateTime.AddDays(-_endatixJwtOptions.RefreshExpiryInDays);

    public TokenDto IssueRefreshToken()
    {
        var token = Guid.NewGuid().ToString("N");
        var expireAt = DateTime.UtcNow.AddDays(_endatixJwtOptions.RefreshExpiryInDays);

        return new TokenDto(token, expireAt);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Clears the user's refresh token and rotates the security and concurrency stamps in one statement, so no earlier
    /// token of the user's renews or switches tenants, and moves the user's access versions in the same transaction, so
    /// every earlier access token is refused on its next request. A renewal checked before it stores nothing, because a renewal
    /// stores only over the refresh token it checked; the new concurrency stamp stops a full-row save of a row loaded
    /// before it from writing the old stamp or refresh token back. A stamped caller writes only while the account still
    /// holds the stamp it was checked against, so a sign-out that lost the race to another account change ends nothing.
    /// Writes across tenants: a sign-out from an assumed session runs in another tenant than the user's own.
    /// </remarks>
    public async Task<Result<bool>> RevokeTokensAsync(User forUser, string? sessionStamp, CancellationToken cancellationToken = default)
    {
        if (forUser == null)
        {
            return Result<bool>.NotFound();
        }

        var account = await SessionsToEndAsync(forUser.Id, sessionStamp, cancellationToken);
        var securityStamp = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var concurrencyStamp = Guid.NewGuid().ToString();
        var rows = account is null ? 0 : await _identityDbContext.UpdateUserMovingAccessVersionAsync(forUser.Id, ct => account.ExecuteUpdateAsync(set => set
            .SetProperty(user => user.RefreshTokenHash, (string?)null)
            .SetProperty(user => user.RefreshTokenExpireAt, (DateTime?)null)
            .SetProperty(user => user.SecurityStamp, securityStamp)
            .SetProperty(user => user.ConcurrencyStamp, concurrencyStamp), ct), cancellationToken);

        return Result.Success(rows == 1);
    }

    /// <summary>
    /// The account row to end the sessions of: for a stamped caller, only while it still holds the stamp the caller's
    /// hash was read from, else null when the caller's session has already ended.
    /// </summary>
    /// <remarks>
    /// A caller without a stamp ends the sessions whatever the account's stamp, newer sessions included. Only access
    /// tokens issued before sessions carried a stamp have none, and they can do this only until they expire.
    /// </remarks>
    private async Task<IQueryable<AppUser>?> SessionsToEndAsync(long userId, string? sessionStamp, CancellationToken cancellationToken)
    {
        var account = _identityDbContext.Users.IgnoreQueryFilters().Where(user => user.Id == userId);
        if (sessionStamp is null)
        {
            return account;
        }

        var current = await account.Select(user => user.SecurityStamp).SingleOrDefaultAsync(cancellationToken);
        return SessionStamp.Matches(sessionStamp, current) ? account.Where(user => user.SecurityStamp == current) : null;
    }
}
