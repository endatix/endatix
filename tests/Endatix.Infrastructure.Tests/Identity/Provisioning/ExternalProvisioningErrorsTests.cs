using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Provisioning;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity.Provisioning;

public sealed class ExternalProvisioningErrorsTests
{
    [Theory]
    [InlineData(AppUser.UniqueConstraints.EmailPerTenant)]
    [InlineData("ix_aspnetusers_tenantid_normalizedemail")]
    public void IsDuplicateEmailConstraintViolation_EmailIndexNamed_ReturnsTrue(string indexName)
    {
        ExternalProvisioningErrors.IsDuplicateEmailConstraintViolation(Violation(indexName)).Should().BeTrue();
    }

    [Fact]
    public void IsDuplicateEmailConstraintViolation_OtherIndexNamed_ReturnsFalse()
    {
        ExternalProvisioningErrors.IsDuplicateEmailConstraintViolation(Violation("UserNameIndex")).Should().BeFalse();
    }

    [Theory]
    [InlineData(AppUser.UniqueConstraints.ExternalIdentityPerTenant)]
    [InlineData("UserNameIndex")]
    [InlineData("PK_UserLogins")]
    [InlineData("pk_aspnetuserlogins")]
    public void IsExternalIdentityConstraintViolation_IdentityConstraintNamed_ReturnsTrue(string constraintName)
    {
        ExternalProvisioningErrors.IsExternalIdentityConstraintViolation(Violation(constraintName)).Should().BeTrue();
    }

    [Fact]
    public void IsExternalIdentityConstraintViolation_EmailIndexNamed_ReturnsFalse()
    {
        ExternalProvisioningErrors.IsExternalIdentityConstraintViolation(Violation(AppUser.UniqueConstraints.EmailPerTenant))
            .Should().BeFalse();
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

    private static DbUpdateException Violation(string constraintName) =>
        new("Saving failed.", new InvalidOperationException($"duplicate key value violates unique constraint \"{constraintName}\""));

    private static IdentityResult Failed(string code) =>
        IdentityResult.Failed(new IdentityError { Code = code, Description = code });
}
