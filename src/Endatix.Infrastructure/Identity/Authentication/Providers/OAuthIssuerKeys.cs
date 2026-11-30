using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using OpenIddict.Validation;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthIssuerKeys(OAuthIssuerOptions options)
{
    private readonly X509SecurityKey[] _verification = options.VerificationCertificatePaths
        .Select(path => Validate(X509CertificateLoader.LoadCertificateFromFile(path), X509KeyUsageFlags.DigitalSignature, false)).ToArray();
    private readonly X509SecurityKey[] _decryption = options.RetiredEncryptionCertificatePaths
        .Select(path => Validate(LoadPrivate(path), X509KeyUsageFlags.KeyEncipherment, true)).ToArray();

    internal void Register(OpenIddictServerBuilder server)
    {
        var signing = Active(options.SigningCertificatePath, X509KeyUsageFlags.DigitalSignature);
        var encryption = Active(options.EncryptionCertificatePath, X509KeyUsageFlags.KeyEncipherment);
        var keys = _verification.Concat(_decryption).Append(signing).Append(encryption).ToArray();
        if (keys.Select(key => key.Certificate.GetPublicKeyString()).Distinct().Count() != keys.Length)
        {
            throw new InvalidOperationException("Use distinct OAuth keys for each purpose and generation.");
        }
        server.AddSigningCertificate(signing.Certificate).AddEncryptionCertificate(encryption.Certificate);
        server.AddEventHandler<OpenIddictServerEvents.HandleJsonWebKeySetRequestContext>(b =>
            b.UseInlineHandler(PublishVerificationKeys));
    }

    private static X509SecurityKey Active(string path, X509KeyUsageFlags usage)
    {
        var certificate = LoadPrivate(path);
        if (certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
        {
            throw new InvalidOperationException("An active OAuth certificate must be within its validity period.");
        }
        return Validate(certificate, usage, true);
    }

    private static X509SecurityKey Validate(X509Certificate2 certificate, X509KeyUsageFlags usage, bool requirePrivate)
    {
        using var rsa = requirePrivate ? certificate.GetRSAPrivateKey() : certificate.GetRSAPublicKey();
        var flags = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        var key = new X509SecurityKey(certificate);
        var algorithm = usage == X509KeyUsageFlags.DigitalSignature ? SecurityAlgorithms.RsaSha256 : SecurityAlgorithms.RsaOAEP;
        if (rsa is null || rsa.KeySize < 2048 || (flags is not null && !flags.KeyUsages.HasFlag(usage))
            || !key.CryptoProviderFactory.IsSupportedAlgorithm(algorithm, key))
        {
            throw new InvalidOperationException("OAuth requires RSA certificates of at least 2048 bits with compatible key usage.");
        }
        return key;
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
