using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Provisioning;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity.Provisioning;

public sealed class ExternalSignInWriteTests
{
    private static readonly ExternalSignInColumns _stored =
        new("Stored name", new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), "[\"Admin\"]");

    [Fact]
    public async Task KeepLoadedRowInStep_TrackedRow_TakesTheStoredColumnsAndStaysUnchanged()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);

        // Act
        new ExternalSignInWrite(db).KeepLoadedRowInStep(user, _stored);

        // Assert
        var entry = db.Entry(user);
        entry.State.Should().Be(EntityState.Unchanged);
        user.DisplayName.Should().Be(_stored.DisplayName);
        user.LastLoginAt.Should().Be(_stored.LastLoginAt);
        user.ExternalRolesJson.Should().Be(_stored.ExternalRolesJson);
        user.EmailConfirmed.Should().BeTrue();
        entry.Property(nameof(AppUser.DisplayName)).OriginalValue.Should().Be(_stored.DisplayName);
    }

    [Fact]
    public async Task KeepLoadedRowInStep_NoDisplayName_LeavesTheLoadedNameUnmodified()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);

        // Act
        new ExternalSignInWrite(db).KeepLoadedRowInStep(user, _stored with { DisplayName = null });

        // Assert
        db.Entry(user).State.Should().Be(EntityState.Unchanged);
        user.DisplayName.Should().Be("Loaded name");
        user.LastLoginAt.Should().Be(_stored.LastLoginAt);
    }

    [Fact]
    public async Task KeepLoadedRowInStep_RowNoLongerTracked_IsLeftAlone()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);
        db.ChangeTracker.Clear();

        // Act
        new ExternalSignInWrite(db).KeepLoadedRowInStep(user, _stored);

        // Assert
        db.Entry(user).State.Should().Be(EntityState.Detached);
        user.DisplayName.Should().Be("Loaded name");
    }

    private static AppIdentityDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<AppUser> SeedAsync(AppIdentityDbContext db)
    {
        AppUser user = new()
        {
            Id = 7,
            TenantId = 1,
            AuthProvider = "Keycloak",
            ExternalSubjectId = "subject-123",
            UserName = "user",
            Email = "user@example.com",
            DisplayName = "Loaded name",
            EmailConfirmed = false,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return user;
    }
}
