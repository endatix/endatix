using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.RefreshToken;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class LoginSessions(ILoginSessionStore store, IUserTokenService tokens, AuthenticatedLogin authenticated) : ILoginSessions
{
    public async Task<Result<AuthTokensDto>> StartAsync(User user, CancellationToken cancellationToken)
    {
        var identity = await store.FindUserAsync(user.Id, cancellationToken);
        if (identity is null || user.TenantId <= 0 || identity.TenantId != user.TenantId)
        {
            return Result.Error("Failed to persist login session.");
        }

        var binding = LoginSessionBinding.Start();
        var refresh = tokens.IssueRefreshToken();
        var issued = await IssueAsync(user, new AccessTokenIssueOptions(user.TenantId) { Binding = binding }, refresh);
        if (!issued.IsSuccess)
        {
            return issued;
        }

        var saved = await store.StartAsync(identity, LoginSession.Start(identity, binding, refresh), cancellationToken);
        return saved ? issued : Result.Error("Failed to persist login session.");
    }

    public async Task<Result<AuthTokensDto>> RedeemAsync(RefreshTokenCommand request, CancellationToken cancellationToken)
    {
        var result = await tokens.ReadAccessTokenSessionAsync(request.AccessToken, validateLifetime: false);
        if (!result.IsSuccess)
        {
            return result.ToErrorResult<AuthTokensDto>();
        }

        var exchange = new RefreshExchange(result.Value, request.RefreshToken, tokens.IssueRefreshToken());
        return await RedeemAsync(exchange, cancellationToken);
    }

    private async Task<Result<AuthTokensDto>> RedeemAsync(RefreshExchange exchange, CancellationToken ct)
    {
        var user = await store.FindUserAsync(exchange.Source.UserId, ct);
        if (user is null || (exchange.Source.Binding is null && !exchange.CanConvert(user)))
        {
            return Invalid();
        }

        var issued = await IssueAsync(user.ToUserEntity(), exchange.Destination, exchange.Replacement);
        if (!issued.IsSuccess)
        {
            return issued;
        }

        var saved = exchange.Source.Binding is null
            ? await store.ConsumeLegacyAsync(user, exchange, ct)
            : await store.RotateAsync(exchange, ct) == 1;
        return saved ? issued : Invalid();
    }

    public async Task<Result<AuthTokensDto>> TransitionAsync(User user, AccessTokenIssueOptions destination, CancellationToken cancellationToken)
    {
        var current = await authenticated.ReadAsync(tokens);
        if (!current.IsSuccess || current.Value.UserId != user.Id || current.Value.Binding is not { } binding)
        {
            return Invalid();
        }

        var target = destination with { Binding = binding.ChangeContext() };
        var refresh = tokens.IssueRefreshToken();
        var issued = await IssueAsync(user, target, refresh);
        if (!issued.IsSuccess)
        {
            return issued;
        }

        var changed = await store.TransitionAsync(new TenantTransition(current.Value, target), refresh, cancellationToken);
        return changed.IsSuccess ? issued : changed.ToErrorResult<AuthTokensDto>();
    }

    public async Task<Result> RevokeAsync(User user, CancellationToken cancellationToken) =>
        await authenticated.RevokeExternalAsync(tokens, user, cancellationToken) ?? await RevokeLocalAsync(user, cancellationToken);

    private async Task<Result> RevokeLocalAsync(User user, CancellationToken cancellationToken)
    {
        var current = await authenticated.ReadAsync(tokens);
        if (!current.IsSuccess || current.Value.UserId != user.Id)
        {
            return Result.Invalid();
        }

        if (current.Value.Binding is null)
        {
            // A legacy access token cannot identify which login owns the remaining hash.
            return Result.Success();
        }

        var changed = await store.RevokeAsync(current.Value, cancellationToken);
        return changed == 1 ? Result.Success() : Result.Invalid();
    }

    private async Task<Result<AuthTokensDto>> IssueAsync(User user, AccessTokenIssueOptions options, TokenDto refresh)
    {
        var access = tokens.IssueAccessToken(user, options);
        if (tokens is not JwtTokenService)
        {
            var parsed = await tokens.ReadAccessTokenSessionAsync(access.Token);
            if (!parsed.IsSuccess || !MatchesIssued(parsed.Value, user, options))
            {
                return Result.Error("The configured token provider cannot issue a renewable login session.");
            }
        }
        return Result.Success(new AuthTokensDto(access, refresh));
    }

    private static bool MatchesIssued(AccessTokenSession parsed, User user, AccessTokenIssueOptions options) =>
        parsed.UserId == user.Id && parsed.TenantId == options.TenantId && parsed.ActorUserId == options.ActorUserId
        && parsed.Binding == options.Binding && !string.IsNullOrWhiteSpace(parsed.Issuer);

    private static Result<AuthTokensDto> Invalid() =>
        Result.Invalid(new ValidationError("The supplied refresh token is invalid!"));
}
