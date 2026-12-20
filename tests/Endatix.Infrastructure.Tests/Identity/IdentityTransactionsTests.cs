using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Endatix.Infrastructure.Tests.Identity;

public sealed class IdentityTransactionsTests
{
    [Fact]
    public async Task InTransactionAsync_WorkThrows_ClearsTheTrackerAndRethrows()
    {
        // Arrange
        await using var db = CreateContext();
        db.Users.Add(new AppUser { Id = 7, TenantId = 1, UserName = "user", Email = "user@example.com" });

        // Act
        var act = () => db.InTransactionAsync<AppUser>(
            () => throw new InvalidOperationException("Save failed."),
            TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task InTransactionAsync_WorkFails_ClearsTheTrackerAndReturnsTheFailure()
    {
        // Arrange
        await using var db = CreateContext();
        db.Users.Add(new AppUser { Id = 7, TenantId = 1, UserName = "user", Email = "user@example.com" });

        // Act
        var result = await db.InTransactionAsync(
            () => Task.FromResult(Result<AppUser>.Error("Refused.")),
            TestContext.Current.CancellationToken);

        // Assert
        result.IsSuccess.Should().BeFalse();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    private static AppIdentityDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
}
