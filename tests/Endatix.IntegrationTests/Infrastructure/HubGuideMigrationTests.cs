using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class HubGuideMigrationTests(DbIntegrationFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upgrade_records_everyone_who_could_already_sign_in_and_nobody_else()
    {
        // Arrange
        await using var database = await JobsTestDatabase.CreateAsync(fixture, Cancellation);
        await using var services = (ServiceProvider)IntegrationCoreMigrationTestHelper.BuildServiceProvider(
            database.ConnectionString, database.Provider);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        // Seeded through the current model, so at the latest schema, then taken back to before the upgrade.
        await db.Database.MigrateAsync(Cancellation);
        db.Users.AddRange(
            Account(1, confirmed: true),
            Account(2, confirmed: false, provider: "Keycloak"),
            Account(3, confirmed: false));
        await db.SaveChangesAsync(Cancellation);
        await db.Database.MigrateAsync("AddDataProtectionKeys", Cancellation);

        // Act
        await db.Database.MigrateAsync(Cancellation);
        db.Users.Add(Account(4, confirmed: true));
        await db.SaveChangesAsync(Cancellation);

        // Assert: 3 is an invitation not activated yet, 4 came after the upgrade.
        var guides = await db.HubGuides.AsNoTracking().OrderBy(guide => guide.UserId).ToListAsync(Cancellation);
        Assert.Equal([1L, 2L], guides.Select(guide => guide.UserId));
        Assert.All(guides, guide => Assert.Equal(0, guide.SeenEdition));
        Assert.All(guides, guide => Assert.True(guide.ChecklistDismissed));
    }

    private static AppUser Account(long id, bool confirmed, string provider = AuthProviders.Endatix) => new()
    {
        Id = id,
        TenantId = 1,
        UserName = $"person-{id}@example.com",
        NormalizedUserName = $"PERSON-{id}@EXAMPLE.COM",
        Email = $"person-{id}@example.com",
        NormalizedEmail = $"PERSON-{id}@EXAMPLE.COM",
        EmailConfirmed = confirmed,
        AuthProvider = provider,
        ExternalSubjectId = provider == AuthProviders.Endatix ? null : $"subject-{id}",
    };
}
