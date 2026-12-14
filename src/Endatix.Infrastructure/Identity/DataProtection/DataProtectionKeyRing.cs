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

    public const string CERTIFICATE_PASSWORD_KEY = $"{DataProtectionKeyOptions.SECTION_NAME}:{nameof(DataProtectionKeyOptions.CertificatePassword)}";

    public const string DECRYPTION_CERTIFICATE_PATHS_KEY = $"{DataProtectionKeyOptions.SECTION_NAME}:DecryptionCertificatePaths";

    /// <summary>
    /// Stores the key ring in <see cref="AppIdentityDbContext"/> and, when a certificate is configured, encrypts new
    /// keys with it. Throws <see cref="OptionsValidationException"/> naming the setting when a certificate cannot be
    /// loaded, or a password or retired certificate is set with no certificate, so the host does not start.
    /// </summary>
    /// <remarks>
    /// The settings are read here rather than validated on start, so the certificates go straight to the Data
    /// Protection builder's own extensions.
    /// </remarks>
    public static IServiceCollection AddEndatixDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(DataProtectionKeyOptions.SECTION_NAME).Get<DataProtectionKeyOptions>()
            ?? new DataProtectionKeyOptions();

        var builder = services.AddDataProtection()
            .SetApplicationName(APPLICATION_NAME)
            .PersistKeysToDbContext<AppIdentityDbContext>();
        UseCertificates(builder, configuration, options);

        return services;
    }

    private static void UseCertificates(IDataProtectionBuilder builder, IConfiguration configuration, DataProtectionKeyOptions options)
    {
        var retiredPaths = RetiredCertificatePaths(configuration);
        if (string.IsNullOrWhiteSpace(options.CertificatePath))
        {
            RefuseWithoutCertificate(options, retiredPaths);
            return;
        }

        var current = LoadCertificate(options.CertificatePath, options.CertificatePassword, CERTIFICATE_PATH_KEY);
        var retired = LoadAll(retiredPaths, options.CertificatePassword, current);
        builder.ProtectKeysWithCertificate(current);
        if (retired.Length > 0)
        {
            builder.UnprotectKeysWithAnyCertificate(retired);
        }
    }

    // A retired certificate or a password alone would start the host and store every new key unencrypted.
    private static void RefuseWithoutCertificate(DataProtectionKeyOptions options, (string Path, string ConfigPath)[] retiredPaths)
    {
        if (!string.IsNullOrEmpty(options.CertificatePassword))
        {
            throw Refused(CERTIFICATE_PASSWORD_KEY, $"is set, but no certificate is: set {CERTIFICATE_PATH_KEY}");
        }

        if (retiredPaths.Length > 0)
        {
            throw Refused(DECRYPTION_CERTIFICATE_PATHS_KEY, $"is set, but no certificate is: set {CERTIFICATE_PATH_KEY}");
        }
    }

    // Read from the configuration children, not the bound array, so an error names the key the operator wrote.
    private static (string Path, string ConfigPath)[] RetiredCertificatePaths(IConfiguration configuration)
    {
        var section = configuration.GetSection(DECRYPTION_CERTIFICATE_PATHS_KEY);
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            throw Refused(DECRYPTION_CERTIFICATE_PATHS_KEY, $"is a single value, but it is a list: set {DECRYPTION_CERTIFICATE_PATHS_KEY}:0");
        }

        return section.GetChildren()
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Value))
            .Select(entry => (entry.Value!, entry.Path))
            .ToArray();
    }

    /// <summary>Loads every retired certificate, or disposes the ones already loaded, and <paramref name="current"/>, and throws.</summary>
    private static X509Certificate2[] LoadAll((string Path, string ConfigPath)[] paths, string? password, X509Certificate2 current)
    {
        List<X509Certificate2> loaded = [];
        try
        {
            foreach (var (path, configPath) in paths)
            {
                loaded.Add(LoadCertificate(path, password, configPath));
            }

            return [.. loaded];
        }
        catch
        {
            loaded.ForEach(certificate => certificate.Dispose());
            current.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Loads a PKCS#12 certificate with an RSA private key, the only kind the key encryption can use, or throws naming
    /// <paramref name="configPath"/>.
    /// </summary>
    private static X509Certificate2 LoadCertificate(string path, string? password, string configPath)
    {
        var certificate = OpenPkcs12(path, password, configPath);
        using var rsaKey = certificate.GetRSAPrivateKey();
        if (rsaKey is null)
        {
            certificate.Dispose();
            throw Refused(configPath, $"points at '{path}', whose certificate has no RSA private key");
        }

        return certificate;
    }

    // Keeps a private key in memory only. Windows otherwise writes a key container to disk for each load; macOS
    // does not support it.
    private static X509KeyStorageFlags KeyStorage =>
        OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;

    private static X509Certificate2 OpenPkcs12(string path, string? password, string configPath)
    {
        var file = ReadFile(path, configPath);
        try
        {
            return X509CertificateLoader.LoadPkcs12(file, password, KeyStorage);
        }
        catch (CryptographicException ex)
        {
            throw Refused(configPath, $"points at '{path}', which is not a PKCS#12 file this password opens ({ex.Message})");
        }
    }

    private static byte[] ReadFile(string path, string configPath)
    {
        if (Directory.Exists(path))
        {
            throw Refused(configPath, $"points at '{path}', which is a folder, not a .pfx file");
        }

        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Refused(configPath, $"points at '{path}', which does not exist");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refused(configPath, $"points at '{path}', which cannot be read ({ex.Message})");
        }
    }

    private static OptionsValidationException Refused(string configPath, string problem) =>
        new(configPath, typeof(DataProtectionKeyOptions), [$"{configPath} {problem}."]);
}
