using Endatix.Core.Abstractions.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Provisioning;

/// <summary>Reads the store and Identity failures external provisioning recovers from or reports.</summary>
internal static class ExternalProvisioningErrors
{
    private static readonly string[] _duplicateEmailIndexNames = [AppUser.UniqueConstraints.EmailPerTenant];
    private static readonly string[] _externalIdentityConstraintNames =
    [
        AppUser.UniqueConstraints.ExternalIdentityPerTenant,
        "UserNameIndex",
        "PK_UserLogins"
    ];

    public static bool IsDuplicateEmailViolation(
        this IUniqueConstraintViolationChecker checker,
        DbUpdateException dbUpdateException)
    {
        return _duplicateEmailIndexNames.Any(indexName => checker.IsViolationOf(dbUpdateException, indexName));
    }

    public static bool IsExternalIdentityViolation(
        this IUniqueConstraintViolationChecker checker,
        DbUpdateException dbUpdateException)
    {
        return _externalIdentityConstraintNames.Any(constraintName =>
            checker.IsViolationOf(dbUpdateException, constraintName));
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
