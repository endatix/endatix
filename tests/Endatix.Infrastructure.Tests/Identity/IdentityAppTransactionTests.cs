using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity;

public sealed class IdentityAppTransactionTests
{
    [Fact]
    public void EnsureOneDatabase_StoresWithDifferentConnectionStrings_ThrowsNamingBothStores()
    {
        // Arrange
        using var identity = Relational("Host=localhost;Database=identity");
        using var app = Relational("Host=localhost;Database=app");

        // Act
        var act = () => IdentityAppTransaction.EnsureOneDatabase(identity.Database, app.Database);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(AppIdentityDbContext)}*{nameof(AppDbContext)}*one database*");
    }

    [Fact]
    public void EnsureOneDatabase_StoresWithOneConnectionString_Passes()
    {
        // Arrange
        using var identity = Relational("Host=localhost;Database=endatix");
        using var app = Relational("Host=localhost;Database=endatix");

        // Act
        var act = () => IdentityAppTransaction.EnsureOneDatabase(identity.Database, app.Database);

        // Assert
        act.Should().NotThrow();
    }

    private static DbContext Relational(string connectionString) =>
        new(new DbContextOptionsBuilder().UseNpgsql(connectionString).Options);
}
