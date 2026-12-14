using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.RefreshToken;

/// <summary>
/// Handles refresh-token rotation. Remints from the access-token session (tid + optional act).
/// </summary>
public class RefreshTokenHandler(IAuthService authService, IUserTokenService tokenService, IAccountGate accountGate) : ICommandHandler<RefreshTokenCommand, Result<AuthTokensDto>>
{
    /// <summary>The one answer for a bad refresh token and for a session that cannot continue.</summary>
    public const string INVALID_REFRESH_TOKEN_MESSAGE = "The supplied refresh token is invalid!";

    public async Task<Result<AuthTokensDto>> Handle(RefreshTokenCommand request, CancellationToken cancellationToken)
    {
        var sessionResult = await tokenService.ReadAccessTokenSessionAsync(request.AccessToken, validateLifetime: false);

        if (sessionResult.IsInvalid())
        {
            return Result.Invalid(sessionResult.ValidationErrors);
        }

        if (!sessionResult.IsSuccess)
        {
            return Result.Error();
        }

        var session = sessionResult.Value;
        var refreshTokenValidationResult = await authService.ValidateRefreshToken(session.UserId, request.RefreshToken, cancellationToken);

        if (refreshTokenValidationResult.IsInvalid())
        {
            return Result.Invalid(refreshTokenValidationResult.ValidationErrors);
        }

        if (!refreshTokenValidationResult.IsSuccess)
        {
            return Result.Error();
        }

        var user = refreshTokenValidationResult.Value;
        var gateResult = await accountGate.CanRenewAsync(user.Id, session.SessionStamp, cancellationToken);
        if (!gateResult.IsSuccess)
        {
            // The same answer as a bad refresh token: the caller learns nothing about the account.
            return Result.Invalid(new ValidationError(INVALID_REFRESH_TOKEN_MESSAGE));
        }

        var accessToken = tokenService.IssueAccessToken(
            user,
            new AccessTokenIssueOptions(
                session.TenantId,
                gateResult.Value,
                session.ActorUserId,
                AccessExpiryMinutes: session.ActorUserId is not null
                    ? AssumeTenantSession.AccessExpiryMinutes
                    : null));
        var refreshToken = tokenService.IssueRefreshToken();

        var storeResult = await authService.StoreRefreshToken(
            user.Id, refreshToken.Token, refreshToken.ExpireAt, gateResult.Value, cancellationToken);
        if (!storeResult.IsSuccess)
        {
            return storeResult.ToErrorResult<AuthTokensDto>();
        }

        return Result.Success(new AuthTokensDto(accessToken, refreshToken));
    }
}
