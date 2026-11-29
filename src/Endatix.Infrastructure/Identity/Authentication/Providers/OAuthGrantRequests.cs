using Endatix.Infrastructure.Data.Config.AppIdentity;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal static class OAuthGrantRequests
{
    internal static void Register(OpenIddictServerBuilder server, Uri resource)
    {
        // The only registered native client has one installation-specific resource URI. It
        // cannot be baked into the static client migration deployed to every installation.
        server.RegisterResources(resource.AbsoluteUri).IgnoreResourcePermissions();
        server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseInlineHandler(context =>
        {
            var request = context.Request;
            if (!AllowedResource(request, resource, required: true) || !RegisteredCallback(request.RedirectUri)
                || string.IsNullOrWhiteSpace(request.State) || request.ResponseType != ResponseTypes.Code
                || request.CodeChallengeMethod != CodeChallengeMethods.Sha256 || !ValidChallenge(request.CodeChallenge))
            {
                context.Reject(Errors.InvalidRequest);
            }
            return default;
        }));
        server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseInlineHandler(context =>
        {
            if (!AllowedResource(context.Request, resource, required: false) || context.Request.Scope is not null)
            {
                context.Reject(Errors.InvalidRequest);
            }
            return default;
        }));
    }

    private static bool AllowedResource(OpenIddictRequest request, Uri resource, bool required) =>
        request.ClientId == OAuthCliRegistration.CLIENT && request.GetAudiences().IsEmpty
        && (request.GetResources().SequenceEqual([resource.AbsoluteUri]) || (!required && request.GetResources().IsEmpty))
        && request.GetScopes().All(scope => scope == Scopes.OfflineAccess);

    private static bool RegisteredCallback(string? redirect) =>
        Uri.TryCreate(redirect, UriKind.Absolute, out var uri) && uri.Port > 0 &&
        (redirect == "http://127.0.0.1/callback" || redirect == $"http://127.0.0.1:{uri.Port}/callback");

    private static bool ValidChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
