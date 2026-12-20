using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Endatix.Tests.Shared;

/// <summary>The key a <see cref="TestCertificates"/> file holds.</summary>
public enum TestCertificateKey
{
    Rsa,
    RsaWithoutPassword,
    RsaPublicOnly,
    Ecdsa,
}

/// <summary>
/// Self-signed certificates written as files for one test and deleted with it, so no certificate is ever committed.
/// Linked into each test project that loads a certificate from a path.
/// </summary>
internal sealed class TestCertificates : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("endatix-certs-").FullName;

    /// <summary>A random password for the files this instance writes.</summary>
    public string Password { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));

    /// <summary>A path in this instance's folder where no file exists.</summary>
    public string MissingPath => Path.Combine(_folder, "missing.pfx");

    /// <summary>
    /// Writes a PKCS#12 file with a new key pair, protected with <see cref="Password"/> unless the key says otherwise,
    /// and returns its path.
    /// </summary>
    public string WritePfx(string name, TestCertificateKey key = TestCertificateKey.Rsa)
    {
        var path = Path.Combine(_folder, $"{name}.pfx");
        var bytes = key switch
        {
            TestCertificateKey.Ecdsa => EcdsaPfx(name),
            TestCertificateKey.RsaPublicOnly => RsaPfx(name, withPrivateKey: false, Password),
            TestCertificateKey.RsaWithoutPassword => RsaPfx(name, withPrivateKey: true, password: null),
            _ => RsaPfx(name, withPrivateKey: true, Password),
        };
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] RsaPfx(string name, bool withPrivateKey, string? password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = SelfSigned(request);
        if (withPrivateKey)
        {
            return certificate.Export(X509ContentType.Pfx, password);
        }

        using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
        return publicOnly.Export(X509ContentType.Pfx, password);
    }

    private byte[] EcdsaPfx(string name)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = SelfSigned(new CertificateRequest($"CN={name}", ecdsa, HashAlgorithmName.SHA256));
        return certificate.Export(X509ContentType.Pfx, Password);
    }

    private static X509Certificate2 SelfSigned(CertificateRequest request) =>
        request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
}
