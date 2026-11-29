using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Builders;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class AuthenticatedLogin(IHttpContextAccessor accessor, AuthProviderRegistry providers)
{
    private async ValueTask<AuthenticateResult?> ProviderAsync()
    {
        var context = accessor.HttpContext;
        var result = context?.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult;
        if (result?.Ticket?.AuthenticationScheme != InfrastructureSecurityBuilder.MULTI_JWT_SCHEME_NAME)
        {
            return result;
        }

        // Authorization names the policy scheme in its ticket. Authenticate through that
        // scheme to recover the concrete handler's validated ticket for this request.
        return await context!.AuthenticateAsync(InfrastructureSecurityBuilder.MULTI_JWT_SCHEME_NAME);
    }

    internal async Task<Result?> RevokeExternalAsync(IUserTokenService tokens, User user, CancellationToken ct)
    {
        var provider = await ProviderAsync();
        if (IsLocal(provider))
        {
            return null;
        }
        if (provider is not { Succeeded: true, Ticket: { } ticket })
        {
            return Result.Invalid();
        }

        var identity = accessor.HttpContext?.User.Identity;
        var scheme = ticket.AuthenticationScheme;
        return identity?.IsAuthenticated == true && ReferenceEquals(ticket.Principal.Identity, identity)
            && scheme != AuthSchemes.EndatixReBac && providers.IsProviderActive(scheme)
            ? await tokens.RevokeTokensAsync(user, ct)
            : Result.Invalid();
    }

    internal async Task<Result<AccessTokenSession>> ReadAsync(IUserTokenService tokens)
    {
        var bearer = BearerAccessTokenResolver.Resolve(accessor);
        var principal = accessor.HttpContext?.User;
        if (bearer is null || principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity
            || !IsLocal(await ProviderAsync()))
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

    internal async Task<Result<AccessTokenSession>> ReadReviewLoginAsync(IUserTokenService tokens)
    {
        if (await ProviderAsync() is not { Succeeded: true, Ticket: { AuthenticationScheme: AuthSchemes.EndatixJwt } ticket }
            || ticket.Principal.Identity is not ClaimsIdentity identity || LoginSessionClaims.HasGrantClaims(identity))
        {
            return Result.Forbidden();
        }

        var signed = await ReadAsync(tokens);
        return signed.IsSuccess && signed.Value is { Binding: not null, ActorUserId: null, UserId: > 0, CarriesGrant: false }
            ? signed : Result.Forbidden();
    }

    private static bool IsLocal(AuthenticateResult? provider) =>
        provider is null or { Succeeded: true, Ticket.AuthenticationScheme: AuthSchemes.EndatixJwt };

    private static bool MatchesAccount(ClaimsPrincipal principal, AccessTokenSession source) =>
        long.TryParse(principal.GetUserId(), out var id) && source.UserId == id
        && source.TenantId == principal.GetTenantId() && source.ActorUserId == principal.GetActorUserId();
}
