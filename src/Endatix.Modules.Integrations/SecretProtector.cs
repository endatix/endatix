using System.Globalization;
using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Modules.Integrations;

internal interface ISecretProtector
{
    string Protect(long tenantId, string column, string plaintext);
    string Unprotect(long tenantId, string column, string ciphertext);
}

internal sealed class SecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private const string ROOT_PURPOSE = "Endatix.Integrations.Connections.Secret.v1";

    public string Protect(long tenantId, string column, string plaintext) =>
        ForColumn(tenantId, column).Protect(plaintext);

    public string Unprotect(long tenantId, string column, string ciphertext) =>
        ForColumn(tenantId, column).Unprotect(ciphertext);

    private IDataProtector ForColumn(long tenantId, string column)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tenantId);
        return provider.CreateProtector(ROOT_PURPOSE, column, tenantId.ToString(CultureInfo.InvariantCulture));
    }
}
