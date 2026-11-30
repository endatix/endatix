using Endatix.Infrastructure.Data.Config.AppIdentity;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthGrantRequests(Uri resource, bool productScopes)
{
    internal void Register(OpenIddictServerBuilder server)
    {
        // The only registered native client has one installation-specific resource URI. It
        // cannot be baked into the static client migration deployed to every installation.
        server.RegisterResources(resource.AbsoluteUri).IgnoreResourcePermissions();
        server.RegisterScopes(Scopes.OfflineAccess);
        if (productScopes)
        {
            IssuerScopes.CheckResponseWriter();
            server.RegisterScopes(IssuerScopes.Products.ToArray());
        }
        server.AddEventHandler<ValidateAuthorizationRequestContext>(b => b.UseInlineHandler(ValidateAuthorization));
        server.AddEventHandler<ValidateTokenRequestContext>(b => b.UseInlineHandler(ValidateToken));
        server.AddEventHandler<ValidateDeviceAuthorizationRequestContext>(b => b.UseInlineHandler(ValidateDevice));
    }

    private ValueTask ValidateDevice(ValidateDeviceAuthorizationRequestContext context)
    {
        if (!AllowedResource(context.Request, required: true))
        {
            context.Reject(Errors.InvalidRequest);
        }
        else if (!AllowedScopes(context.Request))
        {
            context.Reject(Errors.InvalidScope);
        }
        return default;
    }

    private ValueTask ValidateAuthorization(ValidateAuthorizationRequestContext context)
    {
        var request = context.Request;
        if (!AllowedScopes(request))
        {
            context.Reject(Errors.InvalidScope);
            return default;
        }
        if (!AllowedResource(request, required: true) || !RegisteredCallback(request.RedirectUri)
            || string.IsNullOrWhiteSpace(request.State) || request.ResponseType != ResponseTypes.Code
            || request.CodeChallengeMethod != CodeChallengeMethods.Sha256 || !ValidChallenge(request.CodeChallenge))
        {
            context.Reject(Errors.InvalidRequest);
        }
        return default;
    }

    private ValueTask ValidateToken(ValidateTokenRequestContext context)
    {
        if (!AllowedResource(context.Request, required: false) || context.Request.HasParameter(Parameters.Scope))
        {
            context.Reject(Errors.InvalidRequest);
        }
        return default;
    }

    private bool AllowedResource(OpenIddictRequest request, bool required) =>
        request.ClientId == OAuthCliRegistration.CLIENT && request.GetAudiences().IsEmpty
        && (request.GetResources().SequenceEqual([resource.AbsoluteUri]) || (!required && request.GetResources().IsEmpty));

    private bool AllowedScopes(OpenIddictRequest request) =>
        IssuerScopes.FromRequest(request) is { } scopes && (!scopes.HasProducts || productScopes);

    private static bool RegisteredCallback(string? redirect) =>
        Uri.TryCreate(redirect, UriKind.Absolute, out var uri) && uri.Port > 0 &&
        (redirect == "http://127.0.0.1/callback" || redirect == $"http://127.0.0.1:{uri.Port}/callback");

    private static bool ValidChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
