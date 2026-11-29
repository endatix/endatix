using System.Security.Cryptography.X509Certificates;
using Endatix.Infrastructure.Identity.Authorization;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal static class OAuthIssuerRegistration
{
    internal static void Configure(IServiceCollection services, OAuthIssuerOptions options, Uri issuer, Uri resource)
    {
        var signing = LoadCertificate(options.SigningCertificatePath);
        var encryption = LoadCertificate(options.EncryptionCertificatePath);
        if (signing.GetPublicKeyString() == encryption.GetPublicKeyString())
        {
            throw new InvalidOperationException("Use distinct OAuth signing and encryption keys.");
        }

        var stack = services.AddOpenIddict();
        stack.AddCore(core => core.UseEntityFrameworkCore().UseDbContext<AppIdentityDbContext>());
        stack.AddServer(server =>
        {
            server.SetIssuer(issuer).AddSigningCertificate(signing).AddEncryptionCertificate(encryption);
            server.SetAuthorizationEndpointUris("connect/authorize").SetTokenEndpointUris("connect/token");
            server.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
            server.Configure(o => o.CodeChallengeMethods.IntersectWith([CodeChallengeMethods.Sha256]));
            server.RegisterResources(resource.AbsoluteUri).RegisterScopes(Scopes.OfflineAccess);
            server.SetRefreshTokenReuseLeeway(TimeSpan.Zero).DisableAccessTokenEncryption();
            server.AddEventHandler<HandleAuthorizationRequestContext>(b => b.UseInlineHandler(context =>
            {
                context.Reject(Errors.AccessDenied, "Interactive approval is unavailable.");
                return default;
            }));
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
    }

    private static ValueTask RequireCurrentIdentityEndpoint(OpenIddictValidationEvents.ProcessAuthenticationContext context)
    {
        var endpoint = context.Transaction.GetHttpRequest()?.HttpContext.GetEndpoint();
        if (endpoint?.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Any(policy => policy.Policy == AuthorizationPolicies.CurrentUserIdentity) != true)
        {
            context.Reject(Errors.InvalidToken);
        }
        return default;
    }

    private static X509Certificate2 LoadCertificate(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("OAuth requires persistent signing and encryption certificate paths.");
        }
        return X509CertificateLoader.LoadPkcs12FromFile(path, null);
    }
}
