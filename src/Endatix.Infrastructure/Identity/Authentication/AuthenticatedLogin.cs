using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class AuthenticatedLogin(IHttpContextAccessor accessor, AuthProviderRegistry providers)
{
    private AuthenticationTicket? ExternalTicket
    {
        get
        {
            var result = accessor.HttpContext?.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult;
            return result?.Succeeded == true && result.Ticket?.AuthenticationScheme != AuthSchemes.EndatixJwt
                ? result.Ticket : null;
        }
    }

    internal Task<Result>? RevokeExternalAsync(IUserTokenService tokens, User user, CancellationToken ct)
    {
        if (ExternalTicket is not { } ticket)
        {
            return null;
        }

        var identity = accessor.HttpContext?.User.Identity;
        var scheme = ticket.AuthenticationScheme;
        return identity?.IsAuthenticated == true && ReferenceEquals(ticket.Principal.Identity, identity)
            && scheme != AuthSchemes.EndatixReBac && providers.IsProviderActive(scheme)
            ? tokens.RevokeTokensAsync(user, ct)
            : Task.FromResult(Result.Invalid());
    }

    internal async Task<Result<AccessTokenSession>> ReadAsync(IUserTokenService tokens)
    {
        var bearer = BearerAccessTokenResolver.Resolve(accessor);
        var principal = accessor.HttpContext?.User;
        if (ExternalTicket is not null || bearer is null || principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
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

    private static bool MatchesAccount(ClaimsPrincipal principal, AccessTokenSession source) =>
        long.TryParse(principal.GetUserId(), out var id) && source.UserId == id
        && source.TenantId == principal.GetTenantId() && source.ActorUserId == principal.GetActorUserId();
}
