using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authorization.Data;
using Microsoft.AspNetCore.Identity;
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

    /// <summary>Refused before any role is read: the identity context is null, so a role read would fail the call.</summary>
    private static async Task AssertRefusedAsync(AppUser? user, string tokenStamp)
    {
        // Arrange
        var userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null);
        userManager.FindByIdAsync("7").Returns(user);
        DefaultAuthorizationDataProvider provider = new(
            userManager,
            identityDbContext: null!,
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
}
