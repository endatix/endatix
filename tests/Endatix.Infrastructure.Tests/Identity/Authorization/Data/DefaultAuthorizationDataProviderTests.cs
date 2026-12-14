using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authorization.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Identity.Authorization.Data;

public class DefaultAuthorizationDataProviderTests
{
    [Fact]
    public void IsUserInAuthorizationTenantScope_MatchingTenant_ReturnsTrue()
    {
        var user = new AppUser { Id = 7, TenantId = 10 };

        DefaultAuthorizationDataProvider.IsUserInAuthorizationTenantScope(user, 10).Should().BeTrue();
    }

    [Fact]
    public void IsUserInAuthorizationTenantScope_MismatchedTenant_ReturnsFalse()
    {
        var user = new AppUser { Id = 7, TenantId = 10 };

        DefaultAuthorizationDataProvider.IsUserInAuthorizationTenantScope(user, 99).Should().BeFalse();
    }

    [Fact]
    public void IsAssumeTenantSession_ActorMatchesDifferentTenant_ReturnsTrue()
    {
        DefaultAuthorizationDataProvider.IsAssumeTenantSession(7, 7, homeTenantId: 1, requestedTenantId: 99)
            .Should().BeTrue();
    }

    [Fact]
    public void IsAssumeTenantSession_NoActor_ReturnsFalse()
    {
        DefaultAuthorizationDataProvider.IsAssumeTenantSession(7, null, homeTenantId: 1, requestedTenantId: 99)
            .Should().BeFalse();
    }

    [Fact]
    public void IsAssumeTenantSession_UnknownHome_ReturnsFalse()
    {
        DefaultAuthorizationDataProvider.IsAssumeTenantSession(7, 7, homeTenantId: 0, requestedTenantId: 99)
            .Should().BeFalse();
    }

    [Fact]
    public void IsAssumeTenantSession_HomeTenant_ReturnsFalse()
    {
        DefaultAuthorizationDataProvider.IsAssumeTenantSession(7, 7, homeTenantId: 10, requestedTenantId: 10)
            .Should().BeFalse();
    }

    [Fact]
    public async Task GetAuthorizationDataAsync_LockedByAnAdministrator_ReturnsRefusedData() =>
        await AssertRefusedAsync(new AppUser { Id = 7, TenantId = 10, SecurityStamp = "STAMP", LockoutEnd = DateTimeOffset.MaxValue }, "STAMP");

    [Fact]
    public async Task GetAuthorizationDataAsync_StampChangedSinceTheToken_ReturnsRefusedData() =>
        await AssertRefusedAsync(new AppUser { Id = 7, TenantId = 10, SecurityStamp = "STAMP" }, "EARLIER");

    [Fact]
    public async Task GetAuthorizationDataAsync_UserDeleted_ReturnsRefusedData() =>
        await AssertRefusedAsync(user: null, "STAMP");

    /// <summary>Refused before any role is read: the context holds users only, so the refusal comes from the user row.</summary>
    private static async Task AssertRefusedAsync(AppUser? user, string tokenStamp)
    {
        // Arrange
        await using AppIdentityDbContext db = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        if (user is not null)
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        DefaultAuthorizationDataProvider provider = new(
            db,
            Substitute.For<IDateTimeProvider>(),
            Substitute.For<ILogger<DefaultAuthorizationDataProvider>>());

        // Act
        var result = await provider.GetAuthorizationDataAsync(
            7, 10, TestContext.Current.CancellationToken, sessionStamp: SessionStamp.Of(tokenStamp));

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.AccountRefused.Should().BeTrue();
        result.Value.Permissions.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAuthorizationDataAsync_IdentityStoreFails_ReturnsUnavailable()
    {
        // Arrange — a disposed context fails every read, as an unreachable database does.
        AppIdentityDbContext db = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        await db.DisposeAsync();
        DefaultAuthorizationDataProvider provider = new(
            db, Substitute.For<IDateTimeProvider>(), Substitute.For<ILogger<DefaultAuthorizationDataProvider>>());

        // Act
        var result = await provider.GetAuthorizationDataAsync(7, 10, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(Endatix.Core.Infrastructure.Result.ResultStatus.Unavailable);
    }

    [Fact]
    public async Task GetAuthorizationDataAsync_RequestCancelled_ThrowsWithoutAnErrorResult()
    {
        // Arrange
        await using AppIdentityDbContext db = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var logger = Substitute.For<ILogger<DefaultAuthorizationDataProvider>>();
        DefaultAuthorizationDataProvider provider = new(db, Substitute.For<IDateTimeProvider>(), logger);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        // Act
        var act = () => provider.GetAuthorizationDataAsync(7, 10, cancelled.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.DidNotReceive().Log(LogLevel.Error, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception?>(), Arg.Any<Func<object, Exception?, string>>());
    }
}
