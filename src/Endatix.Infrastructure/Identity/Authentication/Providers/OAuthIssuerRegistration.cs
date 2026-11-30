using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthIssuerRegistration(Uri issuer, Uri resource)
{
    internal void Configure(IServiceCollection services, OAuthIssuerOptions options)
    {
        var keys = new OAuthIssuerKeys(options);
        var stack = services.AddOpenIddict();
        stack.AddCore(core =>
        {
            core.DisableEntityCaching();
            core.UseEntityFrameworkCore().UseDbContext<AppIdentityDbContext>();
        });
        stack.AddServer(server => ConfigureServer(server, keys, options.Consent));
        stack.AddValidation(ConfigureResourceValidation);
        keys.ConfigureValidation(services);
        OAuthResourceAdmission.Register(services, issuer);
    }

    private void ConfigureServer(OpenIddictServerBuilder server, OAuthIssuerKeys keys, ConsentOptions? consent)
    {
        keys.Register(server);
        server.SetIssuer(issuer);
        server.SetAuthorizationEndpointUris("connect/authorize").SetTokenEndpointUris("connect/token");
        server.SetRevocationEndpointUris("connect/revoke");
        server.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
        server.Configure(o => o.CodeChallengeMethods.IntersectWith([CodeChallengeMethods.Sha256]));
        server.RegisterScopes(Scopes.OfflineAccess);
        server.SetAccessTokenLifetime(TimeSpan.FromMinutes(15)).SetRefreshTokenLifetime(TimeSpan.FromDays(7));
        server.DisableAccessTokenEncryption();
        new OAuthGrantRequests(resource).Register(server);
        RegisterGrantHandlers(server);
        ConfigureConsent(server, consent);
        server.UseAspNetCore();
    }

    private void ConfigureConsent(OpenIddictServerBuilder server, ConsentOptions? consent)
    {
        if (consent is not null)
        {
            InteractionRegistration.Configure(server, new(issuer, resource, consent));
        }
        else
        {
            server.AddEventHandler(OAuthAuthorization.Unpaired);
        }
    }

    private static void RegisterGrantHandlers(OpenIddictServerBuilder server)
    {
        server.Services.AddScoped<InitialGrantValidation>();
        var exchange = OpenIddictServerHandlers.Exchange.HandleTokenRequest.Descriptor;
        server.RemoveEventHandler(exchange);
        server.AddEventHandler<ProcessRequestContext>(b => b.AddFilter<OpenIddictServerHandlerFilters.RequireTokenRequest>()
            .UseScopedHandler<SingleAttemptTokenRequest>().SetOrder(exchange.Order));
        server.AddEventHandler<HandleTokenRequestContext>(b => b.UseScopedHandler<OAuthTokenExchange>()
            .SetOrder(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 500));
        server.AddEventHandler<ApplyTokenResponseContext>(b => b.UseScopedHandler<OAuthTokenExchange>()
            .SetOrder(int.MinValue + 100));
        var revoke = OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor;
        server.RemoveEventHandler(revoke);
        server.AddEventHandler<HandleRevocationRequestContext>(b => b.UseScopedHandler<OAuthSessionRevocation>().SetOrder(revoke.Order));
    }

    private void ConfigureResourceValidation(OpenIddictValidationBuilder validation)
    {
        validation.UseLocalServer();
        validation.AddAudiences(resource.AbsoluteUri);
        validation.AddEventHandler<OpenIddictValidationEvents.ProcessAuthenticationContext>(b =>
            b.UseInlineHandler(RequireAdmittedEndpoint).SetOrder(int.MinValue + 1));
        validation.AddEventHandler<OpenIddictValidationEvents.ProcessChallengeContext>(b =>
            b.UseInlineHandler(ForbidProductPermission).SetOrder(OpenIddictValidationHandlers.AttachDefaultChallengeError.Descriptor.Order + 500));
        validation.UseAspNetCore();
    }

    private static ValueTask ForbidProductPermission(OpenIddictValidationEvents.ProcessChallengeContext context)
    {
        var http = context.Transaction.GetHttpRequest()?.HttpContext;
        if (http?.Features.Get<OAuthProductScope>() is not null && context.Response.Error == Errors.InsufficientAccess)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            http.Response.Headers.CacheControl = "no-store";
            context.HandleRequest();
        }
        return default;
    }

    private static ValueTask RequireAdmittedEndpoint(OpenIddictValidationEvents.ProcessAuthenticationContext context)
    {
        var http = context.Transaction.GetHttpRequest()?.HttpContext;
        if (http?.GetEndpoint()?.Metadata.Contains(AuthSchemes.OAuthIdentityLookup) != true
            && http?.Features.Get<OAuthProductScope>() is null)
        {
            context.Reject(Errors.InvalidToken);
        }
        return default;
    }
}
