using System.Data.Common;
using Endatix.Core.Entities.Identity;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class PublishPermissionMigrationTests(DbIntegrationFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Inactive_catalog_collision_requires_an_explicit_decision_before_upgrade()
    {
        await using var database = await JobsTestDatabase.CreateAsync(fixture, Cancellation);
        await using var services = MigrationServices(database);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await db.Database.MigrateAsync("RandomizeAccessVersions", Cancellation);
        var permission = new Permission("forms.publish");
        permission.Deactivate();
        db.Permissions.Add(permission);
        await db.SaveChangesAsync(Cancellation);

        var error = await Assert.ThrowsAnyAsync<DbException>(() => db.Database.MigrateAsync(Cancellation));
        Assert.Contains("Resolve the inactive or deleted forms.publish", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(await db.Database.GetAppliedMigrationsAsync(Cancellation),
            id => id.EndsWith("_SeedFormPublishPermission", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrade_grants_publication_once_to_current_editors_and_preserves_their_expiry()
    {
        await using var database = await JobsTestDatabase.CreateAsync(fixture, Cancellation);
        await using var services = MigrationServices(database);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await db.Database.MigrateAsync("RandomizeAccessVersions", Cancellation);
        var edit = await db.Permissions.SingleAsync(p => p.Name == "forms.edit", Cancellation);
        var expiry = DateTime.UtcNow.Date.AddDays(3);
        var existing = new Permission("forms.publish") { Id = 800 };
        db.Permissions.Add(existing);
        AddEditor(10, expiry);
        db.RolePermissions.Add(new RolePermission(10, edit.Id, expiry.AddDays(-1)));
        AddEditor(11, expiry.AddDays(-10));
        AddEditor(12).Revoke();
        AddEditor(13);
        db.RolePermissions.Add(new RolePermission(13, existing.Id, expiry));
        await db.SaveChangesAsync(Cancellation);

        await db.Database.MigrateAsync(Cancellation);

        await AssertMigratedEditorsAsync(db, existing.Id, expiry);
        AddEditor(14);
        await db.SaveChangesAsync(Cancellation);
        Assert.False(await db.RolePermissions.AnyAsync(r => r.RoleId == 14 && r.PermissionId == existing.Id, Cancellation));

        RolePermission AddEditor(long id, DateTime? expiresAt = null)
        {
            db.Roles.Add(new AppRole { Id = id, TenantId = id, Name = "Editor", NormalizedName = "EDITOR" });
            return db.RolePermissions.Add(new RolePermission(id, edit.Id, expiresAt)).Entity;
        }
    }

    [Fact]
    public async Task Downgrade_is_refused_before_changing_grants_or_migration_history()
    {
        // Arrange: a real administrator's choice made after upgrade. Stop at the seed: a later migration's Down
        // runs before the seed refuses, so it would leave the history.
        await using var database = await JobsTestDatabase.CreateAsync(fixture, Cancellation);
        await using var services = MigrationServices(database);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await db.Database.MigrateAsync("SeedFormPublishPermission", Cancellation);
        var publish = await db.Permissions.SingleAsync(p => p.Name == "forms.publish", Cancellation);
        var grant = await db.RolePermissions.SingleAsync(g => g.PermissionId == publish.Id, Cancellation);
        var roleId = grant.RoleId;
        db.RolePermissions.Remove(grant);
        await db.SaveChangesAsync(Cancellation);
        var history = (await db.Database.GetAppliedMigrationsAsync(Cancellation)).ToArray();

        // Act
        var refusal = await Assert.ThrowsAsync<NotSupportedException>(
            () => db.Database.MigrateAsync("RandomizeAccessVersions", Cancellation));

        // Assert: the refusal changed nothing, and a later upgrade keeps the administrator's choice.
        Assert.Contains("Roll back the application", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(history, await db.Database.GetAppliedMigrationsAsync(Cancellation));
        await db.Database.MigrateAsync(Cancellation);
        Assert.True(await db.Permissions.AnyAsync(p => p.Id == publish.Id, Cancellation));
        Assert.True(await db.RolePermissions.AnyAsync(g => g.RoleId == roleId && g.Permission.Name == "forms.edit", Cancellation));
        Assert.False(await db.RolePermissions.AnyAsync(g => g.PermissionId == publish.Id, Cancellation));
    }

    private static ServiceProvider MigrationServices(JobsTestDatabase database) =>
        (ServiceProvider)IntegrationCoreMigrationTestHelper.BuildServiceProvider(database.ConnectionString, database.Provider);

    private static async Task AssertMigratedEditorsAsync(AppIdentityDbContext db, long publishId, DateTime expiry)
    {
        var grants = await db.RolePermissions.AsNoTracking()
            .Where(row => row.PermissionId == publishId)
            .ToDictionaryAsync(row => row.RoleId, row => row.ExpiresAt, Cancellation);
        var creator = await db.Roles.SingleAsync(r => r.TenantId == 0 && r.Name == "Creator", Cancellation);
        Assert.Equal(expiry, grants[10]);
        Assert.Equal(expiry, grants[13]);
        Assert.Null(grants[creator.Id]);
        Assert.DoesNotContain(11, grants.Keys);
        Assert.DoesNotContain(12, grants.Keys);
    }
}
