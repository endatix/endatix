using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Querying;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Identity.Users;

/// <summary>
/// A lock or unlock needs a caller to record as the actor: without a numeric caller id it is refused before anything
/// is written. It also needs the identity and app stores in one database.
/// </summary>
public sealed class AppUserServiceLockTests
{
    private const long TENANT_ID = 1;
    private const long USER_ID = 41;

    private readonly AppIdentityDbContext _identity = new(new DbContextOptionsBuilder<AppIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private readonly AppDbContext _app = Substitute.For<AppDbContext>();

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-number")]
    public async Task LockoutUserAsync_CallerWithoutANumericId_IsUnauthorizedAndLocksNothing(string? callerId)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(lockoutEnd: null, ct);

        // Act
        var result = await Service(callerId).LockoutUserAsync(USER_ID, ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        (await LockoutEndAsync(ct)).Should().BeNull();
        _app.ReceivedCalls().Should().BeEmpty("nothing is written to the app store");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-number")]
    public async Task UnlockUserAsync_CallerWithoutANumericId_IsUnauthorizedAndUnlocksNothing(string? callerId)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await AddUserAsync(lockoutEnd: DateTimeOffset.MaxValue, ct);

        // Act
        var result = await Service(callerId).UnlockUserAsync(USER_ID, ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Unauthorized);
        (await LockoutEndAsync(ct)).Should().Be(DateTimeOffset.MaxValue);
        _app.ReceivedCalls().Should().BeEmpty("nothing is written to the app store");
    }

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

    private AppUserService Service(string? callerId)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(TENANT_ID);
        var userContext = Substitute.For<IUserContext>();
        userContext.GetCurrentUserId().Returns(callerId);
        var roles = Substitute.For<IRoleManagementService>();
        roles.EnsureCurrentUserCanGrantRolesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        roles.EnsureCurrentUserCanModifyPlatformAdminUserAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        return new AppUserService(
            Substitute.For<UserManager<AppUser>>(Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null),
            tenantContext,
            _identity,
            _app,
            Substitute.For<IEmailVerificationService>(),
            userContext,
            Substitute.For<IRelationalSubstringLikeFilter>(),
            Substitute.For<IAuthorizationCache>(),
            roles,
            Substitute.For<IDateTimeProvider>(),
            Substitute.For<ILogger<AppUserService>>());
    }

    private async Task AddUserAsync(DateTimeOffset? lockoutEnd, CancellationToken ct)
    {
        _identity.Users.Add(new AppUser
        {
            Id = USER_ID,
            TenantId = TENANT_ID,
            UserName = "user@example.com",
            Email = "user@example.com",
            SecurityStamp = "SECURITY-STAMP",
            LockoutEnd = lockoutEnd,
        });
        await _identity.SaveChangesAsync(ct);
        _identity.ChangeTracker.Clear();
    }

    private Task<DateTimeOffset?> LockoutEndAsync(CancellationToken ct) =>
        _identity.Users.AsNoTracking().Where(user => user.Id == USER_ID).Select(user => user.LockoutEnd).SingleAsync(ct);
}
