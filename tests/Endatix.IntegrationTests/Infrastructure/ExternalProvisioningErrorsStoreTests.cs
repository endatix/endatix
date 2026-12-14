using Endatix.Core.Abstractions.Data;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The provisioner's lock keeps one host's requests apart, so the race tests no longer reach its store guard. These save
/// the duplicate the guard catches straight to the database and classify the provider's own error.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class ExternalProvisioningErrorsStoreTests(EndatixIntegrationWebHostFixture fixture)
{
    [Fact]
    public async Task Duplicate_email_in_a_tenant_is_a_duplicate_email_violation()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var stored = NewUser(tenantId);
        var duplicate = NewUser(tenantId);
        duplicate.NormalizedEmail = stored.NormalizedEmail;

        // Act
        var violation = await SaveDuplicateAsync(world.Services, stored, duplicate);

        // Assert
        Checker(world).IsDuplicateEmailViolation(violation).Should().BeTrue(violation.InnerException?.Message);
        Checker(world).IsExternalIdentityViolation(violation).Should().BeFalse();
    }

    [Fact]
    public async Task Duplicate_external_subject_in_a_tenant_is_an_external_identity_violation()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var stored = NewUser(tenantId);
        var duplicate = NewUser(tenantId);
        duplicate.ExternalSubjectId = stored.ExternalSubjectId;

        // Act
        var violation = await SaveDuplicateAsync(world.Services, stored, duplicate);

        // Assert
        Checker(world).IsExternalIdentityViolation(violation).Should().BeTrue(violation.InnerException?.Message);
        Checker(world).IsDuplicateEmailViolation(violation).Should().BeFalse();
    }

    [Fact]
    public async Task Duplicate_user_name_is_an_external_identity_violation()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var stored = NewUser(tenantId);
        var duplicate = NewUser(tenantId);
        duplicate.NormalizedUserName = stored.NormalizedUserName;

        // Act
        var violation = await SaveDuplicateAsync(world.Services, stored, duplicate);

        // Assert
        Checker(world).IsExternalIdentityViolation(violation).Should().BeTrue(violation.InnerException?.Message);
    }

    [Fact]
    public async Task Duplicate_external_login_is_an_external_identity_violation()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var first = NewUser(tenantId);
        var second = NewUser(tenantId);
        using (var setup = world.Services.CreateScope())
        {
            var stored = setup.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            stored.Users.AddRange(first, second);
            stored.UserLogins.Add(Login(first));
            await stored.SaveChangesAsync(cancellationToken);
        }

        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        db.UserLogins.Add(Login(second, first.ExternalSubjectId!));

        // Act
        var violation = await CatchAsync(db, cancellationToken);

        // Assert
        Checker(world).IsExternalIdentityViolation(violation).Should().BeTrue(violation.InnerException?.Message);
    }

    private static IUniqueConstraintViolationChecker Checker(IntegrationTestWorld world) =>
        world.Services.GetRequiredService<IUniqueConstraintViolationChecker>();

    private static async Task<DbUpdateException> SaveDuplicateAsync(
        IServiceProvider services, AppUser stored, AppUser duplicate)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        db.Users.Add(stored);
        await db.SaveChangesAsync(cancellationToken);
        db.Users.Add(duplicate);
        return await CatchAsync(db, cancellationToken);
    }

    private static async Task<DbUpdateException> CatchAsync(AppIdentityDbContext db, CancellationToken cancellationToken)
    {
        var save = () => db.SaveChangesAsync(cancellationToken);
        return (await save.Should().ThrowAsync<DbUpdateException>()).Which;
    }

    private static AppUser NewUser(long tenantId)
    {
        var subject = Guid.NewGuid().ToString("N");
        var email = $"{subject}@example.com";
        return new AppUser
        {
            TenantId = tenantId,
            AuthProvider = AuthProviders.Keycloak,
            ExternalSubjectId = subject,
            UserName = subject,
            NormalizedUserName = subject.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
        };
    }

    private static IdentityUserLogin<long> Login(AppUser user, string? providerKey = null) => new()
    {
        LoginProvider = AuthProviders.Keycloak,
        ProviderKey = providerKey ?? user.ExternalSubjectId!,
        ProviderDisplayName = AuthProviders.Keycloak,
        UserId = user.Id,
    };
}
