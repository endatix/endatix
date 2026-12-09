using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Builder;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>Refuses, on every endpoint, a request whose account could not be read.</summary>
public static class UnavailableAccountApplicationBuilderExtensions
{
    /// <summary>
    /// Answers 503 to a request whose token is valid but whose account data could not be read, before any endpoint
    /// runs. Call it right after authentication: an endpoint that allows anonymous access skips authorization, and such
    /// a request must not run as anonymous. A session that has ended is left to authorization, so a public endpoint
    /// serves it as anonymous.
    /// </summary>
    public static IApplicationBuilder UseUnavailableAccountRefusal(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (RefusedPrincipal.IsUnavailable(context.User))
            {
                await RefusedSessionResultHandler.WriteUnavailableAsync(context);
                return;
            }

            await next(context);
        });
}
