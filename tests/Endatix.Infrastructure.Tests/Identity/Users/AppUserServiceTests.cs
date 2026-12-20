using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Querying;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Identity.Users;

public class AppUserServiceTests
{
    private readonly UserManager<AppUser> _userManager;
    private readonly ITenantContext _tenantContext;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly IEmailVerificationService _emailVerificationService;
    private readonly IUserContext _userContext;
    private readonly IRelationalSubstringLikeFilter _substringLikeFilter;
    private readonly IAuthorizationCache _authorizationCache;
    private readonly IRoleManagementService _roleManagementService;
    private readonly ILogger<AppUserService> _logger;
    private readonly AppUserService _userService;

    public AppUserServiceTests()
    {
        _userManager = Substitute.For<UserManager<AppUser>>(
            Substitute.For<IUserStore<AppUser>>(),
            null, null, null, null, null, null, null, null);
        _tenantContext = Substitute.For<ITenantContext>();
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().Options;
        _identityDbContext = Substitute.For<AppIdentityDbContext>(dbOptions);
        _emailVerificationService = Substitute.For<IEmailVerificationService>();
        _userContext = Substitute.For<IUserContext>();
        _substringLikeFilter = Substitute.For<IRelationalSubstringLikeFilter>();
        _authorizationCache = Substitute.For<IAuthorizationCache>();
        _roleManagementService = Substitute.For<IRoleManagementService>();
        _roleManagementService
            .EnsureCurrentUserCanGrantRolesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(Core.Infrastructure.Result.Result.Success());
        _roleManagementService
            .EnsureCurrentUserCanModifyPlatformAdminUserAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(Core.Infrastructure.Result.Result.Success());
        _logger = Substitute.For<ILogger<AppUserService>>();
        _userService = new AppUserService(
            _userManager,
            _tenantContext,
            _identityDbContext,
            Substitute.For<AppDbContext>(),
            _emailVerificationService,
            _userContext,
            _substringLikeFilter,
            _authorizationCache,
            _roleManagementService,
            Substitute.For<IDateTimeProvider>(),
            _logger);
    }



    [Fact]
    public async Task GetUserAsync_NullClaimsPrincipal_ReturnsNotFound()
    {
        // Act
        ClaimsPrincipal? nullClaimsPrincipal = null;
        var result = await _userService.GetUserAsync(nullClaimsPrincipal!, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(Core.Infrastructure.Result.ResultStatus.NotFound);
    }

    [Fact]
    public async Task GetUserAsync_UserNotFound_ReturnsNotFound()
    {
        // Arrange
        var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity());
        _userManager.GetUserAsync(Arg.Any<ClaimsPrincipal>()).Returns(null as AppUser);

        // Act
        var result = await _userService.GetUserAsync(claimsPrincipal, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(Core.Infrastructure.Result.ResultStatus.NotFound);
    }

    [Fact]
    public async Task GetUserAsync_UserFound_ReturnsSuccess()
    {
        // Arrange
        var claimsPrincipal = new ClaimsPrincipal(new ClaimsIdentity());
        var appUser = new AppUser
        {
            Id = 22_111_111_111_111_111,
            TenantId = 1,
            UserName = "test@example.com",
            Email = "test@example.com"
        };
        _userManager.GetUserAsync(Arg.Any<ClaimsPrincipal>()).Returns(appUser);

        // Act
        var result = await _userService.GetUserAsync(claimsPrincipal, TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(Core.Infrastructure.Result.ResultStatus.Ok);
        result.Value.Should().NotBeNull();
        result.Value.Id.Should().Be(appUser.Id);
        result.Value.TenantId.Should().Be(appUser.TenantId);
    }

    [Fact]
    public async Task GetUserAsync_EmailWithWhitespace_UsesTrimmedEmail()
    {
        // Arrange
        var email = "test@example.com";
        var appUser = new AppUser
        {
            Id = 22_111_111_111_111_111,
            TenantId = 1,
            UserName = email,
            Email = email
        };
        _userManager.FindByEmailAsync(email).Returns(appUser);

        // Act
        var result = await _userService.GetUserAsync($" {email} ", TestContext.Current.CancellationToken);

        // Assert
        result.Status.Should().Be(Core.Infrastructure.Result.ResultStatus.Ok);
        await _userManager.Received(1).FindByEmailAsync(email);
    }

    [Fact]
    public void AppUser_IsVerified_ReturnsTrueForExternalUserWithoutConfirmedEmail()
    {
        // Arrange
        var appUser = new AppUser
        {
            AuthProvider = AuthProviders.Keycloak,
            EmailConfirmed = false
        };

        // Act
        var isVerified = appUser.IsVerified;

        // Assert
        isVerified.Should().BeTrue();
    }

    [Theory]
    [InlineData("Endatix")]
    [InlineData("endatix")]
    [InlineData("ENDATIX")]
    public void AppUser_IsExternal_ReturnsFalseForEndatixProviderRegardlessOfCasing(string authProvider)
    {
        // Arrange
        var appUser = new AppUser
        {
            AuthProvider = authProvider,
            EmailConfirmed = false
        };

        // Act & Assert
        appUser.IsExternal.Should().BeFalse();
        appUser.IsVerified.Should().BeFalse();
    }

    [Fact]
    public void ToUserEntity_UsesVerifiedStatusForExternalUser()
    {
        // Arrange
        var appUser = new AppUser
        {
            Id = 22_111_111_111_111_112,
            TenantId = 1,
            AuthProvider = AuthProviders.Keycloak,
            UserName = "external-keycloak-user",
            Email = "external@example.com",
            EmailConfirmed = false
        };

        // Act
        var user = appUser.ToUserEntity();

        // Assert
        user.IsVerified.Should().BeTrue();
    }

    [Fact]
    public void CurrentTenantRoleAssignments_ReturnsCurrentTenantAndNonPlatformSystemAssignmentsForTargetUser()
    {
        // Arrange
        const long userId = 123;
        const long otherUserId = 456;
        const long currentTenantId = 10;
        const long otherTenantId = 20;

        var userRoles = new List<IdentityUserRole<long>>
        {
            new() { UserId = userId, RoleId = 1 },
            new() { UserId = userId, RoleId = 2 },
            new() { UserId = userId, RoleId = 3 },
            new() { UserId = userId, RoleId = 4 },
            new() { UserId = otherUserId, RoleId = 1 }
        }.AsQueryable();

        var roles = new List<AppRole>
        {
            new() { Id = 1, Name = "Custom", TenantId = currentTenantId },
            new() { Id = 2, Name = "OtherTenant", TenantId = otherTenantId },
            new() { Id = 3, Name = SystemRole.Admin.Name, TenantId = 0, IsSystemDefined = true },
            new() { Id = 4, Name = SystemRole.PlatformAdmin.Name, TenantId = 0, IsSystemDefined = true }
        }.AsQueryable();

        // Act
        var removableRoleIds = userRoles
            .CurrentTenantRoleAssignments(roles, userId, currentTenantId)
            .Select(userRole => userRole.RoleId)
            .ToList();

        // Assert
        removableRoleIds.Should().Equal([1, 3]);
    }
}
