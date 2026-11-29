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

        var source = result.Value;
        var user = await store.FindUserAsync(source.UserId, cancellationToken);
        if (user is null)
        {
            return Invalid();
        }

        var refresh = tokens.IssueRefreshToken();
        var binding = source.Binding ?? LoginSessionBinding.Start();
        var saved = source.Binding is null
            ? await MigrateAsync(user, source, request.RefreshToken, LoginSession.Start(user, binding, refresh), cancellationToken)
            : await store.RotateAsync(source, request.RefreshToken, refresh, cancellationToken) == 1;
        var options = new AccessTokenIssueOptions(source.TenantId, source.ActorUserId,
            source.ActorUserId.HasValue ? AssumeTenantSession.AccessExpiryMinutes : null)
        { Binding = binding };
        return saved ? Issue(user.ToUserEntity(), options, refresh) : Invalid();
    }

    private Task<bool> MigrateAsync(AppUser user, AccessTokenSession source, string credential, LoginSession session, CancellationToken ct)
    {
        if (source.ActorUserId.HasValue || user.TenantId != source.TenantId || user.IsExternal)
        {
            return Task.FromResult(false);
        }

        return store.ConsumeLegacyAsync(user, credential, session, ct);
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
        var changed = await store.TransitionAsync(current.Value, target, refresh, cancellationToken);
        return changed == 1 ? Issue(user, target, refresh) : Invalid();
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
        if (bearer is null || principal?.Identity?.IsAuthenticated != true)
        {
            return Result<AccessTokenSession>.Invalid();
        }

        var signed = await tokens.ReadAccessTokenSessionAsync(bearer);
        if (!signed.IsSuccess)
        {
            return signed;
        }

        var source = signed.Value;
        return long.TryParse(principal.GetUserId(), out var id) && source.UserId == id
            && source.TenantId == principal.GetTenantId() && source.ActorUserId == principal.GetActorUserId()
            ? signed : Result<AccessTokenSession>.Invalid();
    }

    private Result<AuthTokensDto> Issue(User user, AccessTokenIssueOptions options, TokenDto refresh) =>
        Result.Success(new AuthTokensDto(tokens.IssueAccessToken(user, options), refresh));

    private static Result<AuthTokensDto> Invalid() =>
        Result.Invalid(new ValidationError("The supplied refresh token is invalid!"));
}
