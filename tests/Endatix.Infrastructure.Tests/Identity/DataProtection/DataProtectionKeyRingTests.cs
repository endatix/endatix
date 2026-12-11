using Endatix.Infrastructure.Identity.DataProtection;
using Endatix.Tests.Shared;
using Microsoft.AspNetCore.DataProtection;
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
        keyManagement.XmlRepository!.GetType().Name.Should().StartWith("EntityFrameworkCoreXmlRepository");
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

    [Fact]
    public void AddEndatixDataProtection_CertificateWithoutPrivateKey_ThrowsNamingTheSetting()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PATH, _certificates.WritePfx("public-only", withPrivateKey: false)),
            (CERTIFICATE_PASSWORD, _certificates.Password));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith(CERTIFICATE_PATH).And.EndWith("whose certificate has no private key.");
    }

    [Fact]
    public void AddEndatixDataProtection_MissingDecryptionCertificate_ThrowsNamingTheEntry()
    {
        // Arrange
        var configuration = Configuration(
            (CERTIFICATE_PASSWORD, _certificates.Password),
            ("Endatix:DataProtection:DecryptionCertificatePaths:0", _certificates.WritePfx("retired")),
            ("Endatix:DataProtection:DecryptionCertificatePaths:1", _certificates.MissingPath));

        // Act
        var act = () => new ServiceCollection().AddEndatixDataProtection(configuration);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().StartWith("Endatix:DataProtection:DecryptionCertificatePaths:1 points at");
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
}
