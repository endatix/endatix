using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal static class OAuthIssuerRegistration
{
    internal static void Configure(IServiceCollection services, OAuthIssuerOptions options, Uri issuer, Uri resource)
    {
        var keys = new OAuthIssuerKeys(options);
        var stack = services.AddOpenIddict();
        stack.AddCore(core =>
        {
            core.DisableEntityCaching();
            core.UseEntityFrameworkCore().UseDbContext<AppIdentityDbContext>();
        });
        stack.AddServer(server =>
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
            OAuthGrantRequests.Register(server, resource);
            var exchange = OpenIddictServerHandlers.Exchange.HandleTokenRequest.Descriptor;
            server.RemoveEventHandler(exchange);
            server.AddEventHandler<ProcessRequestContext>(b => b
                .AddFilter<OpenIddictServerHandlerFilters.RequireTokenRequest>()
                .UseScopedHandler<SingleAttemptTokenRequest>().SetOrder(exchange.Order));
            server.AddEventHandler<HandleAuthorizationRequestContext>(b => b.UseScopedHandler<OAuthAuthorization>());
            server.AddEventHandler<HandleTokenRequestContext>(b => b.UseScopedHandler<OAuthTokenExchange>()
                .SetOrder(OpenIddictServerHandlers.Exchange.AttachPrincipal.Descriptor.Order + 500));
            server.AddEventHandler<ApplyTokenResponseContext>(b => b.UseScopedHandler<OAuthTokenExchange>()
                .SetOrder(int.MinValue + 100));
            server.RemoveEventHandler(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor);
            server.AddEventHandler<HandleRevocationRequestContext>(b => b.UseScopedHandler<OAuthSessionRevocation>()
                .SetOrder(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor.Order));
            server.UseAspNetCore();
        });
        stack.AddValidation(validation =>
        {
            validation.UseLocalServer();
            validation.AddAudiences(resource.AbsoluteUri);
            validation.AddEventHandler<OpenIddictValidationEvents.ProcessAuthenticationContext>(b =>
                b.UseInlineHandler(RequireCurrentIdentityEndpoint).SetOrder(int.MinValue + 1));
            validation.UseAspNetCore();
        });
        keys.ConfigureValidation(services);
    }

    private static ValueTask RequireCurrentIdentityEndpoint(OpenIddictValidationEvents.ProcessAuthenticationContext context)
    {
        var endpoint = context.Transaction.GetHttpRequest()?.HttpContext.GetEndpoint();
        if (endpoint?.Metadata.Contains(AuthSchemes.OAuthIdentityLookup) != true)
        {
            context.Reject(Errors.InvalidToken);
        }
        return default;
    }

}
