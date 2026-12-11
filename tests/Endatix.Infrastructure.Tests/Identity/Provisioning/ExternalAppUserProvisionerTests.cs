#pragma warning disable CS0436 // Npgsql.PostgresException stub (UniqueConstraintViolationCheckerTests) collides with the real package by design.
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Provisioning;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Infrastructure.Tests.Identity.Provisioning;

public sealed class ExternalAppUserProvisionerTests
{
    [Fact]
    public void BuildExternalUserName_WithKeycloakGuidSubject_ReturnsIdentityPolicySafeUserName()
    {
        const string subjectId = "0f6d8b28-e761-4033-8e84-2ddebcec49ce";

        var userName = ExternalAppUserProvisioner.BuildExternalUserName("Keycloak", subjectId);

        userName.Should().NotContain(":");
        userName.Should().NotContain("-");
        userName.All(char.IsLetterOrDigit).Should().BeTrue();
        userName.Should().StartWith("Keycloak0f6d8b28e76140338e842ddebcec49ce");
        userName.Length.Should().BeLessThanOrEqualTo(256);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ProvisionAsync_WithMissingEmail_ReturnsInvalidBeforePersistence(string? email)
    {
        var userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null);
        ExternalAppUserProvisioner provisioner = new(
            identityDbContext: null!,
            userManager,
            Substitute.For<ILogger<ExternalAppUserProvisioner>>(),
            new UniqueConstraintViolationChecker());

        var result = await provisioner.ProvisionAsync(
            tenantId: 1,
            authProvider: "Keycloak",
            externalSubjectId: "subject-123",
            mappedAppRoles: ["Admin"],
            identityProfile: new ExternalIdentityProfile(email, "AppUser"),
            cancellationToken: CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().ContainSingle(error => error.ErrorMessage == "App user email is required.");
        await userManager.DidNotReceiveWithAnyArgs().CreateAsync(default!);
        await userManager.DidNotReceiveWithAnyArgs().UpdateAsync(default!);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ProvisionAsync_WithoutTenant_ReturnsInvalidBeforePersistence(long tenantId)
    {
        var userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null);
        ExternalAppUserProvisioner provisioner = new(
            identityDbContext: null!,
            userManager,
            Substitute.For<ILogger<ExternalAppUserProvisioner>>(),
            new UniqueConstraintViolationChecker());

        var result = await provisioner.ProvisionAsync(
            tenantId,
            authProvider: "Keycloak",
            externalSubjectId: "subject-123",
            mappedAppRoles: ["Admin"],
            identityProfile: new ExternalIdentityProfile("user@example.com", "AppUser"),
            cancellationToken: CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ValidationErrors.Should().ContainSingle(error => error.ErrorMessage == "Tenant ID is required.");
        await userManager.DidNotReceiveWithAnyArgs().CreateAsync(default!);
    }

    [Fact]
    public async Task ProvisionAsync_IdentityRejectsTheProfileRefresh_ReturnsErrorNotAnOutage()
    {
        // Arrange — the stored user's user name is refreshed, and Identity rejects it as taken.
        await using AppIdentityDbContext db = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        db.Users.Add(new AppUser
        {
            Id = 7,
            TenantId = 1,
            AuthProvider = "Keycloak",
            ExternalSubjectId = "subject-123",
            UserName = "old-name",
            Email = "user@example.com",
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null);
        userManager.IsLockedOutAsync(Arg.Any<AppUser>()).Returns(false);
        userManager.SetUserNameAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .Returns(IdentityResult.Failed(new IdentityErrorDescriber().DuplicateUserName("taken")));
        ExternalAppUserProvisioner provisioner = new(
            db, userManager, Substitute.For<ILogger<ExternalAppUserProvisioner>>(), new UniqueConstraintViolationChecker());

        // Act
        var result = await provisioner.ProvisionAsync(
            tenantId: 1,
            authProvider: "Keycloak",
            externalSubjectId: "subject-123",
            mappedAppRoles: ["Admin"],
            identityProfile: new ExternalIdentityProfile("user@example.com", "AppUser"),
            cancellationToken: TestContext.Current.CancellationToken);

        // Assert — a validation failure will not go away on a retry, so it is not reported as an outage (503).
        result.Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Error);
    }

    [Fact]
    public async Task ProvisionAsync_NewUserSaveHitsTheEmailIndex_ReturnsConflict()
    {
        // Arrange
        await using var db = InMemoryIdentityDb();
        var userManager = UserManagerSubstitute();
        userManager.CreateAsync(Arg.Any<AppUser>()).ThrowsAsync(UniqueViolation(AppUser.UniqueConstraints.EmailPerTenant));
        var provisioner = Provisioner(db, userManager);

        // Act
        var result = await ProvisionAsync(provisioner);

        // Assert
        result.Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Conflict);
    }

    [Fact]
    public async Task ProvisionAsync_NewUserSaveHitsTheExternalIdentityIndex_RecoversInsteadOfThrowing()
    {
        // Arrange — the winning request's user is not visible, so recovery reports a failed provisioning.
        await using var db = InMemoryIdentityDb();
        var userManager = UserManagerSubstitute();
        userManager.CreateAsync(Arg.Any<AppUser>())
            .ThrowsAsync(UniqueViolation(AppUser.UniqueConstraints.ExternalIdentityPerTenant));
        var provisioner = Provisioner(db, userManager);

        // Act
        var result = await ProvisionAsync(provisioner);

        // Assert
        result.Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Error);
        result.Errors.Should().ContainSingle("Failed to provision external user.");
    }

    [Fact]
    public async Task ProvisionAsync_ProfileRefreshHitsTheEmailIndex_ReturnsConflict()
    {
        // Arrange
        await using var db = InMemoryIdentityDb();
        db.Users.Add(new AppUser
        {
            Id = 7,
            TenantId = 1,
            AuthProvider = "Keycloak",
            ExternalSubjectId = "subject-123",
            UserName = "old-name",
            Email = "old@example.com",
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var userManager = UserManagerSubstitute();
        userManager.IsLockedOutAsync(Arg.Any<AppUser>()).Returns(false);
        userManager.SetEmailAsync(Arg.Any<AppUser>(), Arg.Any<string>())
            .ThrowsAsync(UniqueViolation(AppUser.UniqueConstraints.EmailPerTenant));
        var provisioner = Provisioner(db, userManager);

        // Act
        var result = await ProvisionAsync(provisioner);

        // Assert
        result.Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Conflict);
    }

    private static DbUpdateException UniqueViolation(string constraintName) =>
        new("save failed", new Npgsql.PostgresException("23505", constraintName, null));

    private static AppIdentityDbContext InMemoryIdentityDb() => new(new DbContextOptionsBuilder<AppIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private static UserManager<AppUser> UserManagerSubstitute() => Substitute.For<UserManager<AppUser>>(
        Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null);

    private static ExternalAppUserProvisioner Provisioner(AppIdentityDbContext db, UserManager<AppUser> userManager) =>
        new(db, userManager, Substitute.For<ILogger<ExternalAppUserProvisioner>>(), new UniqueConstraintViolationChecker());

    private static Task<Endatix.Core.Infrastructure.Result.Result<AppUser>> ProvisionAsync(ExternalAppUserProvisioner provisioner) =>
        provisioner.ProvisionAsync(
            tenantId: 1,
            authProvider: "Keycloak",
            externalSubjectId: "subject-123",
            mappedAppRoles: ["Admin"],
            identityProfile: new ExternalIdentityProfile("user@example.com", "AppUser"),
            cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public void TenantMismatchDocsLink_PointsAtAPageAndAnchorInTheDocs()
    {
        var link = new Uri(ExternalAppUserProvisioner.TENANT_MISMATCH_DOCS);
        var repoRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (repoRoot is not null && !File.Exists(Path.Combine(repoRoot.FullName, "Endatix.slnx")))
        {
            repoRoot = repoRoot.Parent;
        }

        var page = Path.Combine(repoRoot!.FullName, "docs", "endatix-docs", link.AbsolutePath.TrimStart('/') + ".mdx");

        File.Exists(page).Should().BeTrue(page);
        File.ReadAllText(page).Should().Contain($"{{/* {link.Fragment} */}}");
    }
}
