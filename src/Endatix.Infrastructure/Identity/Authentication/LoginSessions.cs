using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.RefreshToken;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class LoginSessions(ILoginSessionStore store, IUserTokenService tokens, IHttpContextAccessor accessor) : ILoginSessions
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
        var saved = await store.StartAsync(identity, LoginSession.Start(identity, binding, refresh), cancellationToken);
        return saved ? Issue(user, new AccessTokenIssueOptions(user.TenantId) { Binding = binding }, refresh)
            : Result.Error("Failed to persist login session.");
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
        if (user is null)
        {
            return Invalid();
        }

        var saved = exchange.Source.Binding is null
            ? exchange.CanConvert(user) && await store.ConsumeLegacyAsync(user, exchange, ct)
            : await store.RotateAsync(exchange, ct) == 1;
        return saved ? Issue(user.ToUserEntity(), exchange.Destination, exchange.Replacement) : Invalid();
    }

    public async Task<Result<AuthTokensDto>> TransitionAsync(User user, AccessTokenIssueOptions destination, CancellationToken cancellationToken)
    {
        var current = await CurrentAsync();
        if (!current.IsSuccess || current.Value.UserId != user.Id || current.Value.Binding is not { } binding)
        {
            return Invalid();
        }

        var target = destination with { Binding = binding.ChangeContext() };
        var refresh = tokens.IssueRefreshToken();
        var changed = await store.TransitionAsync(new TenantTransition(current.Value, target), refresh, cancellationToken);
        return changed.IsSuccess ? Issue(user, target, refresh) : changed.ToErrorResult<AuthTokensDto>();
    }

    public async Task<Result> RevokeAsync(User user, CancellationToken cancellationToken)
    {
        var current = await CurrentAsync();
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

    private async Task<Result<AccessTokenSession>> CurrentAsync()
    {
        var bearer = BearerAccessTokenResolver.Resolve(accessor);
        var principal = accessor.HttpContext?.User;
        if (bearer is null || principal?.Identity is not System.Security.Claims.ClaimsIdentity { IsAuthenticated: true } identity)
        {
            return Result<AccessTokenSession>.Invalid();
        }

        var signed = await tokens.ReadAccessTokenSessionAsync(bearer);
        if (!signed.IsSuccess)
        {
            return signed;
        }

        return MatchesAccount(principal, signed.Value) && LoginSessionClaims.Matches(identity, signed.Value)
            ? signed : Result<AccessTokenSession>.Invalid();
    }

    private static bool MatchesAccount(System.Security.Claims.ClaimsPrincipal principal, AccessTokenSession source) =>
        long.TryParse(principal.GetUserId(), out var id) && source.UserId == id
        && source.TenantId == principal.GetTenantId() && source.ActorUserId == principal.GetActorUserId();

    private Result<AuthTokensDto> Issue(User user, AccessTokenIssueOptions options, TokenDto refresh) =>
        Result.Success(new AuthTokensDto(tokens.IssueAccessToken(user, options), refresh));

    private static Result<AuthTokensDto> Invalid() =>
        Result.Invalid(new ValidationError("The supplied refresh token is invalid!"));
}
