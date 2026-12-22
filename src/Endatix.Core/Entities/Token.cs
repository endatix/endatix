using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Ardalis.GuardClauses;

namespace Endatix.Core.Entities;

public class Token
{
    private const int TOKEN_SIZE_BYTES = 32; // 256 bits

    public string Value { get; private set; } = null!;
    public DateTime? ExpiresAt { get; private set; }

    public bool IsExpired => ExpiresAt.HasValue && DateTime.UtcNow > ExpiresAt.Value;

    private Token() { }

    public Token(int? expiryInHours)
    {
        if (expiryInHours.HasValue)
        {
            Guard.Against.NegativeOrZero(expiryInHours.Value);
        }

        Value = GenerateToken();
        ExpiresAt = expiryInHours.HasValue ? DateTime.UtcNow.AddHours(expiryInHours.Value) : null;
    }

    public void Extend(int? expiryInHours)
    {
        if (expiryInHours.HasValue)
        {
            Guard.Against.NegativeOrZero(expiryInHours.Value);
            ExpiresAt = DateTime.UtcNow.AddHours(expiryInHours.Value);
        }
        else
        {
            ExpiresAt = null; // Remove expiration
        }
    }

    /// <summary>
    /// Whether text from a caller could be a token at all. Check it before a lookup that must not fail: PostgreSQL
    /// refuses some text, such as a NUL character, with an error.
    /// </summary>
    internal static bool IsWellFormed([NotNullWhen(true)] string? value) =>
        value?.Length == TOKEN_SIZE_BYTES * 2 && value.All(char.IsAsciiHexDigit);

    private static string GenerateToken()
    {
        var tokenBytes = new byte[TOKEN_SIZE_BYTES];
        RandomNumberGenerator.Fill(tokenBytes);
        return Convert.ToHexString(tokenBytes);
    }
}
