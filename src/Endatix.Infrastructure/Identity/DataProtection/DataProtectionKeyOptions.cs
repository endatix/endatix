namespace Endatix.Infrastructure.Identity.DataProtection;

/// <summary>
/// Optional certificate encryption of the Data Protection keys the API stores in <c>identity.DataProtectionKeys</c>.
/// With no certificate the keys are stored unencrypted.
/// </summary>
internal sealed class DataProtectionKeyOptions
{
    public const string SECTION_NAME = "Endatix:DataProtection";

    /// <summary>A PKCS#12 (.pfx) file with a private key. New keys are encrypted with it.</summary>
    public string? CertificatePath { get; set; }

    /// <summary>The password of every certificate file this section names; empty when they have none.</summary>
    public string? CertificatePassword { get; set; }

    /// <summary>Retired certificates, kept so the keys they encrypted can still be read.</summary>
    public string[] DecryptionCertificatePaths { get; set; } = [];
}
