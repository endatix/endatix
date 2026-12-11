using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Identity.Authentication;

public sealed class SignInAttemptsTests
{
    private const long USER_ID = 7;
    private static readonly DateTimeOffset _loadedSignIn = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _storedSignIn = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly SignInSession _stored =
        new(USER_ID, "stored-hash", new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc), "stamp");

    [Fact]
    public async Task KeepLoadedRowInStep_SignIn_TakesTheStoredSessionAndStaysUnchanged()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);

        // Act
        CreateAttempts(db).KeepLoadedRowInStep(_stored, _storedSignIn);

        // Assert
        var entry = db.Entry(user);
        entry.State.Should().Be(EntityState.Unchanged);
        user.RefreshTokenHash.Should().Be(_stored.RefreshTokenHash);
        user.RefreshTokenExpireAt.Should().Be(_stored.RefreshTokenExpireAt);
        user.LastLoginAt.Should().Be(_storedSignIn);
        entry.Property(nameof(AppUser.RefreshTokenHash)).OriginalValue.Should().Be(_stored.RefreshTokenHash);
        entry.Property(nameof(AppUser.RefreshTokenExpireAt)).OriginalValue.Should().Be(_stored.RefreshTokenExpireAt);
        entry.Property(nameof(AppUser.LastLoginAt)).OriginalValue.Should().Be(_storedSignIn);
    }

    [Fact]
    public async Task KeepLoadedRowInStep_Renewal_KeepsTheLoadedSignInTimeAndStaysUnchanged()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);

        // Act
        CreateAttempts(db).KeepLoadedRowInStep(_stored, signedInAt: null);

        // Assert
        var entry = db.Entry(user);
        entry.State.Should().Be(EntityState.Unchanged);
        user.RefreshTokenHash.Should().Be(_stored.RefreshTokenHash);
        user.RefreshTokenExpireAt.Should().Be(_stored.RefreshTokenExpireAt);
        user.LastLoginAt.Should().Be(_loadedSignIn);
        entry.Property(nameof(AppUser.RefreshTokenHash)).OriginalValue.Should().Be(_stored.RefreshTokenHash);
        entry.Property(nameof(AppUser.RefreshTokenExpireAt)).OriginalValue.Should().Be(_stored.RefreshTokenExpireAt);
        entry.Property(nameof(AppUser.LastLoginAt)).OriginalValue.Should().Be(_loadedSignIn);
    }

    [Fact]
    public async Task KeepLoadedRowInStep_OtherPendingChange_StaysTheOnlyModifiedColumn()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);
        user.DisplayName = "Pending name";

        // Act
        CreateAttempts(db).KeepLoadedRowInStep(_stored, _storedSignIn);

        // Assert
        var entry = db.Entry(user);
        entry.State.Should().Be(EntityState.Modified);
        entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name)
            .Should().Equal(nameof(AppUser.DisplayName));
    }

    [Fact]
    public async Task KeepLoadedRowInStep_RowNotTracked_IsLeftAlone()
    {
        // Arrange
        await using var db = CreateContext();
        var user = await SeedAsync(db);
        db.ChangeTracker.Clear();

        // Act
        CreateAttempts(db).KeepLoadedRowInStep(_stored, _storedSignIn);

        // Assert
        db.Entry(user).State.Should().Be(EntityState.Detached);
        user.RefreshTokenHash.Should().Be("loaded-hash");
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    private static SignInAttempts CreateAttempts(AppIdentityDbContext db) =>
        new(db, Options.Create(new IdentityOptions()), Substitute.For<IDateTimeProvider>());

    private static AppIdentityDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<AppUser> SeedAsync(AppIdentityDbContext db)
    {
        AppUser user = new()
        {
            Id = USER_ID,
            TenantId = 1,
            UserName = "user",
            Email = "user@example.com",
            RefreshTokenHash = "loaded-hash",
            RefreshTokenExpireAt = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc),
            LastLoginAt = _loadedSignIn,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return user;
    }
}
