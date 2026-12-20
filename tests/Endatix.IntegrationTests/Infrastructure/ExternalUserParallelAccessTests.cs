using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Requests that arrive at once for one Keycloak user each build the user's access. The provisioner is called directly,
/// one scope per request, so the per-token authorization cache cannot serialize them.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class ExternalUserParallelAccessTests(EndatixIntegrationWebHostFixture fixture)
{
    private const int PARALLEL_REQUESTS = 20;

    [Fact]
    public async Task Parallel_access_builds_for_one_user_all_succeed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        (await identity.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue();
        var before = (await identity.StoredAsync(world, cancellationToken)).Single();

        // Act
        var results = await Task.WhenAll(
            Enumerable.Range(0, PARALLEL_REQUESTS).Select(_ => identity.ProvisionAsync(world, tenantId)));

        // Assert
        results.Should().AllSatisfy(result => result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors)));
        var after = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        after.ConcurrencyStamp.Should().Be(before.ConcurrencyStamp, "an access build writes only its own columns");
        after.LastLoginAt.Should().BeAfter(before.LastLoginAt!.Value);
    }

    [Fact]
    public async Task Parallel_access_builds_after_an_email_change_all_succeed()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        (await identity.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue();
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var results = await Task.WhenAll(
            Enumerable.Range(0, PARALLEL_REQUESTS).Select(_ => renamed.ProvisionAsync(world, tenantId)));

        // Assert
        results.Should().AllSatisfy(result => result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors)));
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.Email.Should().Be(renamed.Email);
        stored.EmailConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task Email_change_that_loses_the_race_to_the_same_change_succeeds()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        (await identity.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue();
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var result = await renamed.ProvisionAsync(world, tenantId, new Race(RacePoint.BeforeEmailSave, async () =>
            (await renamed.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue()));

        // Assert
        result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors));
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.Email.Should().Be(renamed.Email);
        stored.EmailConfirmed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Email_change_that_loses_the_race_to_a_removal_is_refused_and_not_written(bool inTenantScope)
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" },
            cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: cancellationToken);
        var renamed = identity with { Email = $"renamed-{identity.Email}", InTenantScope = inTenantScope };

        // Act: the removal rotates the stamp, so the email save fails and the build reloads the moved row.
        var result = await renamed.ProvisionAsync(world, tenantId, new Race(RacePoint.BeforeEmailSave, async () =>
        {
            using var removed = await admin.DeleteAsync(new Uri($"/api/users/{signedIn.Value.Id}", UriKind.Relative), cancellationToken);
            removed.IsSuccessStatusCode.Should().BeTrue(await removed.Content.ReadAsStringAsync(cancellationToken));
        }));

        // Assert
        result.Status.Should().Be(ResultStatus.Forbidden);
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.TenantId.Should().Be(0);
        stored.Email.Should().Be(identity.Email);
    }

    [Fact]
    public async Task Email_change_that_loses_the_race_to_an_administrator_lock_is_refused_and_not_written()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var result = await renamed.ProvisionAsync(world, tenantId, new Race(RacePoint.BeforeEmailSave, () => LockAsync(world, signedIn.Value.Id)));

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle()
            .Which.Email.Should().Be(identity.Email);
    }

    [Fact]
    public async Task Parallel_first_sign_ins_create_one_user()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();

        // Act
        var results = await Task.WhenAll(
            Enumerable.Range(0, PARALLEL_REQUESTS).Select(_ => identity.ProvisionAsync(world, tenantId)));

        // Assert
        results.Should().AllSatisfy(result => result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors)));
        (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task Sign_in_write_that_loses_the_race_to_a_removal_is_refused()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" },
            cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var before = (await identity.StoredAsync(world, cancellationToken)).Single();
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: cancellationToken);

        // Act
        var result = await identity.ProvisionAsync(world, tenantId, new Race(RacePoint.AfterLockCheck, async () =>
        {
            using var removed = await admin.DeleteAsync(new Uri($"/api/users/{signedIn.Value.Id}", UriKind.Relative), cancellationToken);
            removed.IsSuccessStatusCode.Should().BeTrue(await removed.Content.ReadAsStringAsync(cancellationToken));
        }));

        // Assert
        result.Status.Should().Be(ResultStatus.Forbidden);
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.TenantId.Should().Be(0);
        stored.LastLoginAt.Should().Be(before.LastLoginAt);
    }

    [Fact]
    public async Task Sign_in_without_a_display_name_keeps_a_rename_saved_after_the_load()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New() with { DisplayName = null };
        await identity.SeedAsync(world, tenantId);
        var seeded = (await identity.StoredAsync(world, cancellationToken)).Single();

        // Act
        var result = await identity.ProvisionAsync(world, tenantId, new Race(RacePoint.AfterLockCheck, () =>
            ChangeAsync(world, seeded.Id, (userManager, user) =>
            {
                user.DisplayName = "Renamed";
                return userManager.UpdateAsync(user);
            })));

        // Assert
        result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors));
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.DisplayName.Should().Be("Renamed");
        stored.LastLoginAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Sign_in_write_that_loses_the_race_to_an_administrator_lock_is_refused()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var before = (await identity.StoredAsync(world, cancellationToken)).Single();

        // Act
        var result = await identity.ProvisionAsync(
            world, tenantId, new Race(RacePoint.AfterLockCheck, () => LockAsync(world, signedIn.Value.Id)));

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle()
            .Which.LastLoginAt.Should().Be(before.LastLoginAt);
    }

    [Fact]
    public async Task Email_change_that_loses_the_race_to_a_deletion_fails_without_writing()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var result = await renamed.ProvisionAsync(world, tenantId, new Race(RacePoint.BeforeEmailSave, () => DeleteAsync(world, signedIn.Value.Id)));

        // Assert
        result.Status.Should().Be(ResultStatus.Error);
        (await identity.StoredAsync(world, cancellationToken)).Should().BeEmpty();
    }

    private static async Task DeleteAsync(IntegrationTestWorld world, long userId)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await userManager.FindByIdAsync(userId.ToString());
        (await userManager.DeleteAsync(user!)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task Email_and_user_name_change_that_loses_both_saves_to_a_parallel_request_succeeds()
    {
        // Arrange: a user stored with a legacy user name; the build changes both the email and the user name.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var userId = signedIn.Value.Id;
        await ChangeAsync(world, userId, (userManager, user) => userManager.SetUserNameAsync(user, $"legacy{userId}"));
        var renamed = identity with { Email = $"renamed-{identity.Email}" };
        var canonicalUserName = ExternalAppUserProvisioner.BuildExternalUserName(AuthProviders.Keycloak, identity.Subject);

        // Act: a parallel request saves the email first, then the user name first, so the build needs a third attempt.
        var result = await renamed.ProvisionAsync(
            world,
            tenantId,
            new Race(RacePoint.BeforeEmailSave, () => ChangeAsync(world, userId, (userManager, user) => userManager.SetEmailAsync(user, renamed.Email))),
            new Race(RacePoint.BeforeUserNameSave, () => ChangeAsync(world, userId, (userManager, user) => userManager.SetUserNameAsync(user, canonicalUserName))));

        // Assert
        result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors));
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.Email.Should().Be(renamed.Email);
        stored.UserName.Should().Be(canonicalUserName);
        stored.EmailConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task Email_change_that_loses_every_attempt_fails_with_the_concurrency_error()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var userId = signedIn.Value.Id;
        var renamed = identity with { Email = $"renamed-{identity.Email}" };
        Race rotation = new(RacePoint.BeforeEmailSave, () => ChangeAsync(world, userId, (userManager, user) => userManager.UpdateAsync(user)));

        // Act: another save lands before every email save the build tries.
        var result = await renamed.ProvisionAsync(world, tenantId, rotation, rotation with { }, rotation with { }, rotation with { });

        // Assert
        result.Status.Should().Be(ResultStatus.Error);
        result.Errors.Should().ContainSingle().Which.Should().Be(new IdentityErrorDescriber().ConcurrencyFailure().Description);
        (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle()
            .Which.Email.Should().Be(identity.Email);
    }

    [Fact]
    public async Task Rename_whose_user_name_save_fails_leaves_the_stored_names_unchanged()
    {
        // Arrange: a legacy user name and a new email, and the canonical user name already taken by another user, so
        // the build saves the email and then fails on the user name.
        var cancellationToken = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, cancellationToken);
        var tenantId = world.Tenants[0].Id;
        var identity = KeycloakIdentity.New();
        var signedIn = await identity.ProvisionAsync(world, tenantId);
        signedIn.IsSuccess.Should().BeTrue();
        var userId = signedIn.Value.Id;
        await ChangeAsync(world, userId, (userManager, user) => userManager.SetUserNameAsync(user, $"legacy{userId}"));
        var other = await KeycloakIdentity.New().ProvisionAsync(world, tenantId);
        other.IsSuccess.Should().BeTrue();
        var canonicalUserName = ExternalAppUserProvisioner.BuildExternalUserName(AuthProviders.Keycloak, identity.Subject);
        await ChangeAsync(world, other.Value.Id, (userManager, user) => userManager.SetUserNameAsync(user, canonicalUserName));
        var before = (await identity.StoredAsync(world, cancellationToken)).Single();
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var result = await renamed.ProvisionAsync(world, tenantId);

        // Assert: the email save rolled back with the failed user name save.
        result.Status.Should().Be(ResultStatus.Error);
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.Email.Should().Be(before.Email);
        stored.UserName.Should().Be(before.UserName);
        stored.EmailConfirmed.Should().Be(before.EmailConfirmed);
        stored.SecurityStamp.Should().Be(before.SecurityStamp);
    }

    /// <summary>Another request's save through its own UserManager.</summary>
    private static async Task ChangeAsync(IntegrationTestWorld world, long userId, Func<UserManager<AppUser>, AppUser, Task<IdentityResult>> change)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await userManager.FindByIdAsync(userId.ToString());
        (await change(userManager, user!)).Succeeded.Should().BeTrue();
    }

    /// <summary>An administrator's lock, saved through the UserManager as the lock endpoint saves it.</summary>
    private static async Task LockAsync(IntegrationTestWorld world, long userId)
    {
        using var scope = world.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = await userManager.FindByIdAsync(userId.ToString());
        user!.LockoutEnd = AccountLock.DeactivatedFrom;
        (await userManager.UpdateAsync(user)).Succeeded.Should().BeTrue();
    }
}
