using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Modules.Integrations.Tests;

public sealed class SecretProtectorTests
{
    [Fact]
    public void Protect_BindsThePayloadToItsTenantAndColumn()
    {
        // Arrange
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        const string column = "CustomHeadersCiphertext";

        // Act
        var ciphertext = protector.Protect(42, column, "sample");

        // Assert
        Assert.Equal("sample", protector.Unprotect(42, column, ciphertext));
        Assert.Throws<CryptographicException>(() => protector.Unprotect(43, column, ciphertext));
        Assert.Throws<CryptographicException>(() => protector.Unprotect(42, "SigningSecretCiphertext", ciphertext));
    }
}
