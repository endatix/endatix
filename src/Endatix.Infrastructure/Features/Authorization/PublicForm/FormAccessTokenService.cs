using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Endatix.Infrastructure.Features.Authorization.PublicForm;

/// <summary>
/// Issues and validates minimal HS256 ReBAC JWTs for public form surface (form id + tenant id).
/// Payload: <c>iss</c> (ReBAC issuer), <c>aud</c>, <c>exp</c>, <c>resourceType=form</c>, <c>resourceId</c>, <c>tid</c>,
/// <c>grant</c> (<c>public</c> or <c>private</c>), and <c>rsp</c> / <c>rsp_exp</c> when issued for a response.
/// </summary>
/// <remarks>
/// Registered as scoped with <see cref="IOptionsSnapshot{TOptions}"/> so signing key and issuer track configuration
/// reloads per request scope.
/// </remarks>
internal sealed class FormAccessTokenService : IFormAccessTokenService
{
    /// <summary>HS256 requires at least 256 bits (32 bytes) of key material; we validate UTF-8-encoded length.</summary>
    private const int MIN_SIGNING_KEY_UTF8_BYTE_LENGTH = 32;

    private static readonly TimeSpan _clockSkew = TimeSpan.FromSeconds(15);

    private readonly EndatixJwtOptions _options;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly TokenValidationParameters _validationParameters;
    private readonly SigningCredentials _signingCredentials;

    public FormAccessTokenService(IOptionsSnapshot<EndatixJwtOptions> options, IDateTimeProvider dateTimeProvider)
    {
        Guard.Against.Null(options);
        Guard.Against.Null(dateTimeProvider);

        _options = options.Value;
        _dateTimeProvider = dateTimeProvider;

        Guard.Against.NullOrWhiteSpace(_options.SigningKey);
        Guard.Against.NegativeOrZero(_options.FormAccessTokenExpiryMinutes);

        var signingKeyBytes = Encoding.UTF8.GetBytes(_options.SigningKey);
        if (signingKeyBytes.Length < MIN_SIGNING_KEY_UTF8_BYTE_LENGTH)
        {
            // InvalidOperationException: SigningKey is options config, not a ctor parameter (CA2208 / Sonar).
            throw new InvalidOperationException(
                "EndatixJwtOptions.SigningKey must provide at least 256 bits (32 bytes) of key material when UTF-8 encoded (HS256).");
        }

        Guard.Against.NullOrEmpty(_options.Audiences);
        Guard.Against.NullOrWhiteSpace(_options.ReBacIssuer);

        var signingKey = new SymmetricSecurityKey(signingKeyBytes);
        _signingCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        _validationParameters = new TokenValidationParameters
        {
            IssuerSigningKey = signingKey,
            ValidIssuers = [_options.ReBacIssuer],
            ValidAudiences = _options.Audiences,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ClockSkew = _clockSkew
        };
    }

    private static JwtSecurityTokenHandler CreateTokenHandler()
    {
        var handler = new JwtSecurityTokenHandler
        {
            MapInboundClaims = false
        };
        return handler;
    }

    /// <inheritdoc />
    public Result<FormAccessTokenDto> CreateToken(long formId, long tenantId, bool isPublicGrant = true) =>
        CreateToken(new FormRuntimeScope(formId, tenantId, isPublicGrant, IsEnabled: true), response: null);

    /// <inheritdoc />
    public Result<FormAccessTokenDto> CreateToken(FormRuntimeScope form, BoundResponse? response)
    {
        Guard.Against.NegativeOrZero(form.FormId);
        Guard.Against.NegativeOrZero(form.TenantId);

        var expiresUtc = _dateTimeProvider.UtcNow.AddMinutes(_options.FormAccessTokenExpiryMinutes).UtcDateTime;
        JwtSecurityToken token = new(
            issuer: _options.ReBacIssuer,
            audience: _options.Audiences[0],
            claims: [.. FormClaims(form), .. ResponseClaims(response)],
            expires: expiresUtc,
            signingCredentials: _signingCredentials);

        var tokenString = CreateTokenHandler().WriteToken(token);
        return Result.Success(new FormAccessTokenDto(tokenString, expiresUtc));
    }

    private static Claim[] FormClaims(FormRuntimeScope form) =>
    [
        new Claim(JwtReBacClaims.RESOURCE_TYPE, JwtReBacClaims.RESOURCE_TYPE_VALUE_FORM),
        new Claim(JwtReBacClaims.RESOURCE_ID, form.FormId.ToString()),
        new Claim(ClaimNames.TenantId, form.TenantId.ToString()),
        new Claim(
            JwtReBacClaims.GRANT,
            form.IsPublic ? JwtReBacClaims.GRANT_VALUE_PUBLIC : JwtReBacClaims.GRANT_VALUE_PRIVATE)
    ];

    private static IEnumerable<Claim> ResponseClaims(BoundResponse? response)
    {
        if (response is null)
        {
            yield break;
        }

        yield return new Claim(JwtReBacClaims.RESPONSE_ID, response.SubmissionId.ToString(CultureInfo.InvariantCulture));
        if (response.LinkEndsAtUtc is { } linkEndsAt)
        {
            yield return new Claim(JwtReBacClaims.RESPONSE_LINK_ENDS, EpochTime.GetIntDate(linkEndsAt).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A link expiry that cannot be read counts as past, so the response opens nothing.</summary>
    private static BoundResponse? ReadResponse(ClaimsPrincipal principal)
    {
        if (!long.TryParse(principal.FindFirst(JwtReBacClaims.RESPONSE_ID)?.Value, CultureInfo.InvariantCulture, out var submissionId))
        {
            return null;
        }

        DateTime? linkEndsAt = null;
        if (principal.FindFirst(JwtReBacClaims.RESPONSE_LINK_ENDS)?.Value is { } raw)
        {
            linkEndsAt = long.TryParse(raw, CultureInfo.InvariantCulture, out var seconds) ? EpochTime.DateTime(seconds) : DateTime.UnixEpoch;
        }

        return new BoundResponse(submissionId, linkEndsAt);
    }

    /// <inheritdoc />
    public Result<FormAccessTokenClaims> ValidateToken(string token)
    {
        Guard.Against.NullOrWhiteSpace(token);

        try
        {
            var principal = CreateTokenHandler().ValidateToken(token, _validationParameters, out var validatedToken);
            if (validatedToken is not JwtSecurityToken jwtToken)
            {
                return Result.Invalid(FormAccessTokenErrors.ValidationErrors.InvalidToken);
            }

            var resourceType = principal.FindFirst(JwtReBacClaims.RESOURCE_TYPE)?.Value;
            if (resourceType != JwtReBacClaims.RESOURCE_TYPE_VALUE_FORM)
            {
                return Result.Invalid(FormAccessTokenErrors.ValidationErrors.InvalidToken);
            }

            var formIdRaw = principal.FindFirst(JwtReBacClaims.RESOURCE_ID)?.Value;
            if (!long.TryParse(formIdRaw, out var formId) || formId <= 0)
            {
                return Result.Invalid(FormAccessTokenErrors.ValidationErrors.InvalidToken);
            }

            var tidRaw = principal.FindFirst(ClaimNames.TenantId)?.Value;
            if (!long.TryParse(tidRaw, out var tenantId) || tenantId <= 0)
            {
                return Result.Invalid(FormAccessTokenErrors.ValidationErrors.InvalidToken);
            }

            var expiresAtUtc = jwtToken.ValidTo.ToUniversalTime();
            var isPublicGrant = principal.FindFirst(JwtReBacClaims.GRANT)?.Value != JwtReBacClaims.GRANT_VALUE_PRIVATE;
            return Result.Success(new FormAccessTokenClaims(formId, tenantId, expiresAtUtc, isPublicGrant) { Response = ReadResponse(principal) });
        }
        catch (SecurityTokenExpiredException)
        {
            return Result.Invalid(FormAccessTokenErrors.ValidationErrors.TokenExpired);
        }
        catch (SecurityTokenException)
        {
            return Result.Invalid(FormAccessTokenErrors.ValidationErrors.InvalidToken);
        }
    }
}
