using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Tenants;

/// <summary>
/// Write rules shared by every use case that names a tenant: the platform's create and update, and a tenant's own
/// settings.
/// </summary>
public static class TenantWriteRules
{
    /// <summary>The name to store: without the spaces around it, and not empty.</summary>
    /// <param name="name">The name as it was sent.</param>
    /// <param name="identifier">The request field an error points at.</param>
    internal static Result<string> NameToStore(string? name, string identifier)
    {
        var trimmed = name?.Trim();
        return string.IsNullOrEmpty(trimmed) ? Result.Invalid(InvalidName(identifier)) : Result.Success(trimmed);
    }

    public static ValidationError InvalidName(string identifier) => new()
    {
        Identifier = identifier,
        ErrorMessage = "Tenant name cannot be empty."
    };
}
