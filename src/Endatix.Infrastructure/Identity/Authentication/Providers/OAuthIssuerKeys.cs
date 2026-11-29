using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using OpenIddict.Validation;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthIssuerKeys(OAuthIssuerOptions options)
{
    private readonly X509SecurityKey[] _verification = options.VerificationCertificatePaths
        .Select(path => new X509SecurityKey(X509CertificateLoader.LoadCertificateFromFile(path))).ToArray();
    private readonly X509SecurityKey[] _decryption = options.RetiredEncryptionCertificatePaths
        .Select(path => new X509SecurityKey(LoadPrivate(path))).ToArray();

    internal void Register(OpenIddictServerBuilder server)
    {
        var signing = LoadPrivate(options.SigningCertificatePath);
        var encryption = LoadPrivate(options.EncryptionCertificatePath);
        if (signing.GetPublicKeyString() == encryption.GetPublicKeyString())
        {
            throw new InvalidOperationException("Use distinct OAuth signing and encryption keys.");
        }
        server.AddSigningCertificate(signing).AddEncryptionCertificate(encryption);
        server.AddEventHandler<OpenIddictServerEvents.HandleJsonWebKeySetRequestContext>(b =>
            b.UseInlineHandler(PublishVerificationKeys));
    }

    internal void ConfigureValidation(IServiceCollection services)
    {
        // Retained keys verify or decrypt only. Registering them as issuing credentials would
        // let the library's certificate ordering select a different private key after restart.
        services.PostConfigure<OpenIddictServerOptions>(o =>
        {
            var parameters = o.TokenValidationParameters;
            parameters.IssuerSigningKeys = parameters.IssuerSigningKeys.Concat(_verification);
            parameters.TokenDecryptionKeys = parameters.TokenDecryptionKeys.Concat(_decryption);
        });
        services.PostConfigure<OpenIddictValidationOptions>(o =>
        {
            foreach (var key in _verification)
            {
                o.Configuration!.SigningKeys.Add(key);
            }
        });
    }

    private ValueTask PublishVerificationKeys(OpenIddictServerEvents.HandleJsonWebKeySetRequestContext context)
    {
        foreach (var key in _verification)
        {
            var jwk = JsonWebKeyConverter.ConvertFromX509SecurityKey(key, representAsRsaKey: true);
            jwk.Use = "sig";
            jwk.Alg = SecurityAlgorithms.RsaSha256;
            context.Keys.Add(jwk);
        }
        return default;
    }

    private static X509Certificate2 LoadPrivate(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("OAuth requires persistent signing and encryption certificate paths.");
        }
        return X509CertificateLoader.LoadPkcs12FromFile(path, null);
    }
}
