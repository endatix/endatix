using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Answers 401 for a request whose session was refused (<see cref="RefusedPrincipal"/>). The token's scheme itself
/// succeeded, so the default handler would forbid (403); a refused session must sign in again instead.
/// </summary>
internal sealed class RefusedSessionResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    /// <inheritdoc />
    public Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        var result = authorizeResult.Forbidden && RefusedPrincipal.IsRefused(context.User)
            ? PolicyAuthorizationResult.Challenge()
            : authorizeResult;
        return _default.HandleAsync(next, context, policy, result);
    }
}
