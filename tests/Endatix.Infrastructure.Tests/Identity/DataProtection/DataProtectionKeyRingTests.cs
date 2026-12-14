using System.Runtime.Versioning;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.DataProtection;
using Endatix.Tests.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Identity.DataProtection;

public sealed class DataProtectionKeyRingTests : IDisposable
{
    private const string CERTIFICATE_PATH = "Endatix:DataProtection:CertificatePath";
    private const string CERTIFICATE_PASSWORD = "Endatix:DataProtection:CertificatePassword";

    private readonly TestCertificates _certificates = new();

    public void Dispose() => _certificates.Dispose();

    [Fact]
    public void AddEndatixDataProtection_NoCertificate_StoresKeysInTheIdentityDatabaseUnencrypted()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddEndatixDataProtection(Configuration());

        // Assert
        using var provider = services.BuildServiceProvider();
        var keyManagement = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value;
        keyManagement.XmlRepository.Should().BeOfType<EntityFrameworkCoreXmlRepository<AppIdentityDbContext>>();
        keyManagement.XmlEncryptor.Should().BeNull();
        provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator.Should().Be("endatix");
    }

    [Fact]
    public void AddEndatixDataProtection_Certificate_EncryptsNewKeysWithIt()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("current")),
            (CERTIFICATE_PASSWORD, _certificates.Password));

        // Act
        services.AddEndatixDataProtection(configuration);

        // Assert
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor.Should().BeOfType<CertificateXmlEncryptor>();
    }

    [Fact]
    public void AddEndatixDataProtection_CertificateWithoutPassword_LoadsWithNoPasswordSet()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = Configuration((CERTIFICATE_PATH, _certificates.WritePfx("no-password", TestCertificateKey.RsaWithoutPassword)));

        // Act
        services.AddEndatixDataProtection(configuration);

        // Assert
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlEncryptor.Should().BeOfType<CertificateXmlEncryptor>();
    }

    [Fact]
    public void AddEndatixDataProtection_PasswordWithoutCertificate_ThrowsNamingTheSetting()
    {
        // Arrange
        var configuration = Configuration((CERTIFICATE_PASSWORD, _certificates.Password));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage($"{CERTIFICATE_PASSWORD} is set, but no certificate is: set {CERTIFICATE_PATH}.");
    }

    [Fact]
    public void AddEndatixDataProtection_PasswordAndDecryptionCertificatesWithoutCertificate_ThrowsNamingThePassword()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PASSWORD, _certificates.Password),
            ("Endatix:DataProtection:DecryptionCertificatePaths:0", _certificates.WritePfx("retired")));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage($"{CERTIFICATE_PASSWORD} is set, but no certificate is: set {CERTIFICATE_PATH}.");
    }

    [Fact]
    public void AddEndatixDataProtection_DecryptionCertificatePathsAsASingleValue_ThrowsNamingTheSetting()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("current")),
            (CERTIFICATE_PASSWORD, _certificates.Password),
            ("Endatix:DataProtection:DecryptionCertificatePaths", _certificates.WritePfx("retired")));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage("Endatix:DataProtection:DecryptionCertificatePaths is a single value, but it is a list: set Endatix:DataProtection:DecryptionCertificatePaths:0.");
    }

    [Fact]
    public void AddEndatixDataProtection_MissingCertificateFile_ThrowsNamingTheSetting()
    {
        // Arrange
        var configuration = Configuration((CERTIFICATE_PATH, _certificates.MissingPath));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage($"{CERTIFICATE_PATH} points at '{_certificates.MissingPath}', which does not exist.");
    }

    [Fact]
    public void AddEndatixDataProtection_CertificateFileInAMissingFolder_ThrowsNamingTheSetting()
    {
        // Arrange
        var path = Path.Combine(_certificates.MissingPath, "certificate.pfx");
        var configuration = Configuration((CERTIFICATE_PATH, path));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage($"{CERTIFICATE_PATH} points at '{path}', which does not exist.");
    }

    [Fact]
    public void AddEndatixDataProtection_CertificatePathIsAFolder_ThrowsNamingTheSetting()
    {
        // Arrange
        var folder = Path.GetDirectoryName(_certificates.MissingPath)!;
        var configuration = Configuration((CERTIFICATE_PATH, folder));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage($"{CERTIFICATE_PATH} points at '{folder}', which is a folder, not a .pfx file.");
    }

    [Fact]
    public void AddEndatixDataProtection_WrongPassword_ThrowsNamingTheSetting()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("current")),
            (CERTIFICATE_PASSWORD, "not-the-password"));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith(CERTIFICATE_PATH).And.Contain("not a PKCS#12 file this password opens");
    }

    [Theory]
    [InlineData(TestCertificateKey.RsaPublicOnly)]
    [InlineData(TestCertificateKey.Ecdsa)]
    public void AddEndatixDataProtection_CertificateWithoutAnRsaPrivateKey_ThrowsNamingTheSetting(TestCertificateKey key)
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("no-rsa-key", key)),
            (CERTIFICATE_PASSWORD, _certificates.Password));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith(CERTIFICATE_PATH).And.EndWith("whose certificate has no RSA private key.");
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void AddEndatixDataProtection_UnreadableCertificateFile_ThrowsNamingTheSetting()
    {
        // Arrange
        Assert.SkipWhen(OperatingSystem.IsWindows(), "File modes are Unix only.");
        var path = _certificates.WritePfx("unreadable");
        File.SetUnixFileMode(path, UnixFileMode.None);
        Assert.SkipWhen(CanRead(path), "This user reads files whatever their mode, as root does.");
        var configuration = Configuration((CERTIFICATE_PATH, path), (CERTIFICATE_PASSWORD, _certificates.Password));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith($"{CERTIFICATE_PATH} points at '{path}', which cannot be read");
    }

    [Fact]
    public void AddEndatixDataProtection_BlankDecryptionCertificateEntry_IsSkipped()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("current")),
            (CERTIFICATE_PASSWORD, _certificates.Password),
            ("Endatix:DataProtection:DecryptionCertificatePaths:0", " "),
            ("Endatix:DataProtection:DecryptionCertificatePaths:1", _certificates.WritePfx("retired")));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddEndatixDataProtection_DecryptionCertificatesWithoutCertificate_ThrowsNamingTheSetting()
    {
        // Arrange
        var configuration = Configuration(
            ("Endatix:DataProtection:DecryptionCertificatePaths:0", _certificates.WritePfx("retired", TestCertificateKey.RsaWithoutPassword)));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .WithMessage($"Endatix:DataProtection:DecryptionCertificatePaths is set, but no certificate is: set {CERTIFICATE_PATH}.");
    }

    [Fact]
    public void AddEndatixDataProtection_MissingDecryptionCertificate_ThrowsNamingTheEntry()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("current")),
            (CERTIFICATE_PASSWORD, _certificates.Password),
            ("Endatix:DataProtection:DecryptionCertificatePaths:0", _certificates.WritePfx("retired")),
            ("Endatix:DataProtection:DecryptionCertificatePaths:1", _certificates.MissingPath));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith("Endatix:DataProtection:DecryptionCertificatePaths:1 points at");
    }

    private static bool CanRead(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
}
