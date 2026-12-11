using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.DataProtection;

/// <summary>
/// One Data Protection key ring for every API instance: stored in the identity database, so a token one instance
/// protects (a password reset link) can be read by every other instance and after a restart.
/// </summary>
internal static class DataProtectionKeyRing
{
    /// <summary>Every host must use the same name; a different name cannot read the others' payloads.</summary>
    public const string APPLICATION_NAME = "endatix";

    public const string CERTIFICATE_PATH_KEY = $"{DataProtectionKeyOptions.SECTION_NAME}:{nameof(DataProtectionKeyOptions.CertificatePath)}";

    public const string DECRYPTION_CERTIFICATE_PATHS_KEY =
        $"{DataProtectionKeyOptions.SECTION_NAME}:{nameof(DataProtectionKeyOptions.DecryptionCertificatePaths)}";

    /// <summary>
    /// Stores the key ring in <see cref="AppIdentityDbContext"/> and, when a certificate is configured, encrypts new
    /// keys with it. Throws <see cref="OptionsValidationException"/> naming the setting when a certificate cannot be
    /// loaded, so the host does not start.
    /// </summary>
    /// <remarks>
    /// The settings are read here rather than validated on start: the Data Protection builder takes the certificates
    /// while services are registered.
    /// </remarks>
    public static IServiceCollection AddEndatixDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(DataProtectionKeyOptions.SECTION_NAME).Get<DataProtectionKeyOptions>()
            ?? new DataProtectionKeyOptions();

        var builder = services.AddDataProtection()
            .SetApplicationName(APPLICATION_NAME)
            .PersistKeysToDbContext<AppIdentityDbContext>();
        UseCertificates(builder, options);

        return services;
    }

    private static void UseCertificates(IDataProtectionBuilder builder, DataProtectionKeyOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.CertificatePath))
        {
            builder.ProtectKeysWithCertificate(LoadCertificate(options.CertificatePath, options.CertificatePassword, CERTIFICATE_PATH_KEY));
        }

        var retired = (options.DecryptionCertificatePaths ?? [])
            .Select((path, index) => (Path: path, ConfigPath: $"{DECRYPTION_CERTIFICATE_PATHS_KEY}:{index}"))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Path))
            .Select(entry => LoadCertificate(entry.Path, options.CertificatePassword, entry.ConfigPath))
            .ToArray();
        if (retired.Length > 0)
        {
            builder.UnprotectKeysWithAnyCertificate(retired);
        }
    }

    /// <summary>
    /// Loads a PKCS#12 certificate with an RSA private key, the only kind the key encryption can use, or throws naming
    /// <paramref name="configPath"/>.
    /// </summary>
    internal static X509Certificate2 LoadCertificate(string path, string? password, string configPath)
    {
        if (!File.Exists(path))
        {
            throw Refused(configPath, $"points at '{path}', which does not exist");
        }

        var certificate = OpenPkcs12(path, password, configPath);
        using var rsaKey = certificate.GetRSAPrivateKey();
        if (rsaKey is null)
        {
            certificate.Dispose();
            throw Refused(configPath, $"points at '{path}', whose certificate has no RSA private key");
        }

        return certificate;
    }

    private static X509Certificate2 OpenPkcs12(string path, string? password, string configPath)
    {
        var file = ReadFile(path, configPath);
        try
        {
            return X509CertificateLoader.LoadPkcs12(file, password);
        }
        catch (CryptographicException ex)
        {
            throw Refused(configPath, $"points at '{path}', which is not a PKCS#12 file this password opens ({ex.Message})");
        }
    }

    private static byte[] ReadFile(string path, string configPath)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refused(configPath, $"points at '{path}', which cannot be read ({ex.Message})");
        }
    }

    private static OptionsValidationException Refused(string configPath, string problem) =>
        new(configPath, typeof(DataProtectionKeyOptions), [$"{configPath} {problem}."]);
}
