using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Provisioning;

/// <summary>Reads the store and Identity failures external provisioning recovers from or reports.</summary>
internal static class ExternalProvisioningErrors
{
    private static readonly string[] _duplicateEmailIndexNames =
    [
        AppUser.UniqueConstraints.EmailPerTenant,
        "IX_AspNetUsers_TenantId_NormalizedEmail"
    ];
    private static readonly string[] _externalIdentityConstraintNames =
    [
        AppUser.UniqueConstraints.ExternalIdentityPerTenant,
        "UserNameIndex",
        "PK_UserLogins",
        "PK_AspNetUserLogins"
    ];

    public static bool IsDuplicateEmailConstraintViolation(DbUpdateException dbUpdateException)
    {
        return _duplicateEmailIndexNames.Any(indexName =>
            dbUpdateException.ToString().Contains(indexName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsExternalIdentityConstraintViolation(DbUpdateException dbUpdateException)
    {
        return _externalIdentityConstraintNames.Any(constraintName =>
            dbUpdateException.ToString().Contains(constraintName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsConcurrencyFailure(IdentityResult result)
    {
        return result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
    }

    public static bool IsExternalIdentityConflict(IdentityResult result)
    {
        return result.Errors.Any(error =>
            error.Code.Contains("Duplicate", StringComparison.OrdinalIgnoreCase) ||
            error.Code.Contains("LoginAlreadyAssociated", StringComparison.OrdinalIgnoreCase));
    }
}
