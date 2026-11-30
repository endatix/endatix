using System.Buffers.Text;
using System.Text.Json;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal static class ProductGrant
{
    private static readonly JsonDocumentOptions _strict = new() { AllowDuplicateProperties = false };

    // Read only after OpenIddict authenticates the presented bearer. Its claims
    // normalization loses the distinction between a scope string and an array.
    internal static bool Contains(string validatedBearer, string required)
    {
        try
        {
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(validatedBearer.Split('.')[1]), _strict);
            return Contains(payload.RootElement, required);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Contains(JsonElement claims, string required)
    {
        if (claims.TryGetProperty("scp", out _) || !claims.TryGetProperty("scope", out var scope)
            || scope.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var words = scope.GetString()!.Split(' ');
        return words.All(IsScopeToken) && words.Distinct(StringComparer.Ordinal).Count() == words.Length
            && words.Contains(required, StringComparer.Ordinal);
    }

    private static bool IsScopeToken(string word) => word.Length > 0 &&
        word.All(c => c is '!' or (>= '#' and <= '[') or (>= ']' and <= '~'));
}
