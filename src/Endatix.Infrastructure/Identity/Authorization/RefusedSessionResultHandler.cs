using System.Text.Json;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Answers a request whose session was refused (<see cref="RefusedPrincipal"/>). The token's scheme itself succeeded,
/// so the default handler would forbid (403). A session that has ended is answered 401, so the client signs in again;
/// an account that could not be read is answered 503 with no challenge, so the client keeps its tokens and retries.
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
        if (!authorizeResult.Succeeded && RefusedPrincipal.IsUnavailable(context.User))
        {
            await WriteUnavailableAsync(context);
            return;
        }

        if (!authorizeResult.Forbidden || !RefusedPrincipal.IsRefused(context.User))
        {
            await _default.HandleAsync(next, context, policy, authorizeResult);
            return;
        }

        await _default.HandleAsync(next, context, policy, PolicyAuthorizationResult.Challenge());
        await WriteProblemAsync(context, StatusCodes.Status401Unauthorized, "This session has ended. Sign in again.");
    }

    /// <summary>Answers 503 with the API's problem body and no challenge: the account could not be read.</summary>
    internal static async Task WriteUnavailableAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await WriteProblemAsync(context, StatusCodes.Status503ServiceUnavailable, "The account could not be read. Try again shortly.");
    }

    /// <summary>
    /// The API's problem body, like other refusals, so a client can tell it apart from a dropped connection. When no
    /// problem writer accepts the request (an <c>Accept</c> header without JSON), the body is written as JSON anyway.
    /// </summary>
    private static async Task WriteProblemAsync(HttpContext context, int status, string detail)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        ProblemDetails problem = new() { Status = status, Detail = detail };
        if (context.RequestServices.GetService<IProblemDetailsService>() is { } problems
            && await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem }))
        {
            return;
        }

        await context.Response.WriteAsJsonAsync(problem, (JsonSerializerOptions?)null, "application/problem+json", context.RequestAborted);
    }
}
