#pragma warning disable CS0436 // Npgsql.PostgresException / Microsoft.Data.SqlClient.SqlException stubs (UniqueConstraintViolationCheckerTests) collide with the real packages by design.
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Provisioning;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity.Provisioning;

public sealed class ExternalProvisioningErrorsTests
{
    private static readonly UniqueConstraintViolationChecker _checker = new();

    [Theory]
    [InlineData(AppUser.UniqueConstraints.EmailPerTenant)]
    [InlineData("ix_users_tenantid_normalizedemail")]
    public void IsDuplicateEmailViolation_PostgresUniqueViolationOfTheIndex_ReturnsTrue(string indexName)
    {
        DbUpdateException exception = new("save failed", new Npgsql.PostgresException("23505", indexName, null));

        _checker.IsDuplicateEmailViolation(exception).Should().BeTrue();
        _checker.IsExternalIdentityViolation(exception).Should().BeFalse();
    }

    [Theory]
    [InlineData(AppUser.UniqueConstraints.ExternalIdentityPerTenant)]
    [InlineData("UserNameIndex")]
    [InlineData("PK_UserLogins")]
    [InlineData("pk_userlogins")]
    public void IsExternalIdentityViolation_PostgresUniqueViolationOfTheConstraint_ReturnsTrue(string constraintName)
    {
        DbUpdateException exception = new("save failed", new Npgsql.PostgresException("23505", constraintName, null));

        _checker.IsExternalIdentityViolation(exception).Should().BeTrue();
        _checker.IsDuplicateEmailViolation(exception).Should().BeFalse();
    }

    [Fact]
    public void IsDuplicateEmailViolation_SqlServerFilteredUniqueIndex_ReturnsTrue()
    {
        const string message = "Cannot insert duplicate key row in object 'identity.Users' with unique index " +
            "'IX_Users_TenantId_NormalizedEmail'. The duplicate key value is (1, USER@EXAMPLE.COM).";
        DbUpdateException exception = new("save failed", new Microsoft.Data.SqlClient.SqlException(2601, message));

        _checker.IsDuplicateEmailViolation(exception).Should().BeTrue();
    }

    [Fact]
    public void IsExternalIdentityViolation_SqlServerPrimaryKeyViolation_ReturnsTrue()
    {
        const string message = "Violation of PRIMARY KEY constraint 'PK_UserLogins'. " +
            "Cannot insert duplicate key in object 'identity.UserLogins'.";
        DbUpdateException exception = new("save failed", new Microsoft.Data.SqlClient.SqlException(2627, message));

        _checker.IsExternalIdentityViolation(exception).Should().BeTrue();
    }

    [Theory]
    [InlineData(AppUser.UniqueConstraints.EmailPerTenant)]
    [InlineData(AppUser.UniqueConstraints.ExternalIdentityPerTenant)]
    [InlineData("UserNameIndex")]
    [InlineData("PK_UserLogins")]
    public void Classifiers_NonUniqueFailureNamingTheConstraint_ReturnFalse(string constraintName)
    {
        // A foreign key failure that names the constraint, and a message that only quotes it.
        DbUpdateException foreignKey = new("save failed", new Npgsql.PostgresException("23503", constraintName, null));
        DbUpdateException quoted = new($"save failed near {constraintName}", new InvalidOperationException(constraintName));

        foreach (var exception in new[] { foreignKey, quoted })
        {
            _checker.IsDuplicateEmailViolation(exception).Should().BeFalse();
            _checker.IsExternalIdentityViolation(exception).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("IX_AspNetUsers_TenantId_NormalizedEmail")]
    [InlineData("PK_AspNetUserLogins")]
    public void Classifiers_IndexNameNoMigrationCreates_ReturnFalse(string constraintName)
    {
        DbUpdateException exception = new("save failed", new Npgsql.PostgresException("23505", constraintName, null));

        _checker.IsDuplicateEmailViolation(exception).Should().BeFalse();
        _checker.IsExternalIdentityViolation(exception).Should().BeFalse();
    }

    [Theory]
    [InlineData(nameof(IdentityErrorDescriber.ConcurrencyFailure), true)]
    [InlineData(nameof(IdentityErrorDescriber.DuplicateUserName), false)]
    public void IsConcurrencyFailure_ReadsTheErrorCode(string code, bool expected)
    {
        ExternalProvisioningErrors.IsConcurrencyFailure(Failed(code)).Should().Be(expected);
    }

    [Theory]
    [InlineData(nameof(IdentityErrorDescriber.DuplicateUserName), true)]
    [InlineData(nameof(IdentityErrorDescriber.DuplicateEmail), true)]
    [InlineData(nameof(IdentityErrorDescriber.LoginAlreadyAssociated), true)]
    [InlineData(nameof(IdentityErrorDescriber.ConcurrencyFailure), false)]
    public void IsExternalIdentityConflict_ReadsTheErrorCode(string code, bool expected)
    {
        ExternalProvisioningErrors.IsExternalIdentityConflict(Failed(code)).Should().Be(expected);
    }

    private static IdentityResult Failed(string code) =>
        IdentityResult.Failed(new IdentityError { Code = code, Description = code });
}
