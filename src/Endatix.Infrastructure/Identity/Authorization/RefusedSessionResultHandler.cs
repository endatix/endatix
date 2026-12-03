using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Answers 401 for a request whose session was refused (<see cref="RefusedPrincipal"/>). The token's scheme itself
/// succeeded, so the default handler would forbid (403); a refused session must sign in again instead.
/// </summary>
internal sealed class RefusedSessionResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    /// <inheritdoc />
    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (!authorizeResult.Forbidden || !RefusedPrincipal.IsRefused(context.User))
        {
            await _default.HandleAsync(next, context, policy, authorizeResult);
            return;
        }

        await _default.HandleAsync(next, context, policy, PolicyAuthorizationResult.Challenge());
        await WriteProblemAsync(context);
    }

    /// <summary>The API's problem body for the 401, like other refusals, so a client can tell it apart from a dropped connection.</summary>
    private static async Task WriteProblemAsync(HttpContext context)
    {
        if (context.Response.HasStarted || context.RequestServices.GetService<IProblemDetailsService>() is not { } problems)
        {
            return;
        }

        await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = { Status = StatusCodes.Status401Unauthorized, Detail = "This session has ended. Sign in again." }
        });
    }
}
