using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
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
        var result = await renamed.ProvisionAsync(world, tenantId, race: new(RacePoint.BeforeEmailSave, async () =>
            (await renamed.ProvisionAsync(world, tenantId)).IsSuccess.Should().BeTrue()));

        // Assert
        result.Status.Should().Be(ResultStatus.Ok, string.Join("; ", result.Errors));
        var stored = (await identity.StoredAsync(world, cancellationToken)).Should().ContainSingle().Subject;
        stored.Email.Should().Be(renamed.Email);
        stored.EmailConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task Email_change_that_loses_the_race_to_a_removal_is_refused_and_not_written()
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
        var renamed = identity with { Email = $"renamed-{identity.Email}" };

        // Act
        var result = await renamed.ProvisionAsync(world, tenantId, race: new(RacePoint.BeforeEmailSave, async () =>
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
        var result = await renamed.ProvisionAsync(world, tenantId, race: new(RacePoint.BeforeEmailSave, () => LockAsync(world, signedIn.Value.Id)));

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
        var result = await identity.ProvisionAsync(world, tenantId, race: new(RacePoint.AfterLockCheck, async () =>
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
        var result = await renamed.ProvisionAsync(world, tenantId, race: new(RacePoint.BeforeEmailSave, () => DeleteAsync(world, signedIn.Value.Id)));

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
