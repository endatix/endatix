using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Endatix.Tests.Shared;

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

    /// <summary>Writes a PKCS#12 file with a new RSA key pair, protected with <see cref="Password"/>, and returns its path.</summary>
    public string WritePfx(string name, bool withPrivateKey = true)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.Combine(_folder, $"{name}.pfx");
        File.WriteAllBytes(path, withPrivateKey ? certificate.Export(X509ContentType.Pfx, Password) : PublicPartOnly(certificate));
        return path;
    }

    private byte[] PublicPartOnly(X509Certificate2 certificate)
    {
        using var publicOnly = X509CertificateLoader.LoadCertificate(certificate.RawData);
        return publicOnly.Export(X509ContentType.Pfx, Password);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
