using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Repositories;
using Endatix.Infrastructure.Identity.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Infrastructure.Tests.Identity.Services;

/// <summary>A role save that loses a race with another change answers a conflict, not an error.</summary>
public sealed class RoleManagementServiceConflictTests : IAsyncDisposable
{
    private const long TENANT_ID = 7;
    private const string ROLE_NAME = "Designers";

    private readonly ConflictingIdentityDbContext _db;
    private readonly IRolesRepository _rolesRepository = Substitute.For<IRolesRepository>();
    private readonly RoleManagementService _service;

    public RoleManagementServiceConflictTests()
    {
        _db = new ConflictingIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(TENANT_ID);
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimNames.UserId, "42")], "test"))
            }
        };
        var currentUser = Substitute.For<ICurrentUserAuthorizationService>();
        currentUser.GetAuthorizationDataAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success(AuthorizationData.ForAuthenticatedUser("42", TENANT_ID, [SystemRole.Admin.Name], [])));
        _service = new RoleManagementService(
            Substitute.For<UserManager<AppUser>>(Substitute.For<IUserStore<AppUser>>(), null, null, null, null, null, null, null, null),
            _db,
            tenantContext,
            _rolesRepository,
            httpContextAccessor,
            currentUser,
            Substitute.For<IAuthorizationCache>(),
            Substitute.For<ILogger<RoleManagementService>>());
    }

    [Fact]
    public async Task UpdateRoleAsync_SaveLosesARace_ReturnsConflict()
    {
        await SeedRoleAsync();
        _db.ConflictOnSave = true;

        var result = await _service.UpdateRoleAsync(ROLE_NAME, "Revised", ["forms.view"], TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Conflict);
    }

    [Fact]
    public async Task DeleteRoleAsync_DeleteLosesARace_ReturnsConflict()
    {
        await SeedRoleAsync();
        _rolesRepository.DeleteRoleAsync(Arg.Any<AppRole>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new DbUpdateConcurrencyException("The role changed."));

        var result = await _service.DeleteRoleAsync(ROLE_NAME, TestContext.Current.CancellationToken);

        result.Status.Should().Be(ResultStatus.Conflict);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private async Task SeedRoleAsync()
    {
        var role = new AppRole
        {
            Id = 100,
            Name = ROLE_NAME,
            NormalizedName = ROLE_NAME.ToUpperInvariant(),
            TenantId = TENANT_ID,
            IsActive = true
        };
        _db.Roles.Add(role);
        var permission = new Permission("forms.view") { Id = 200 };
        _db.Permissions.Add(permission);
        _db.RolePermissions.Add(new RolePermission(role.Id, permission.Id) { Id = 300 });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();
    }

    private sealed class ConflictingIdentityDbContext(DbContextOptions<AppIdentityDbContext> options) : AppIdentityDbContext(options)
    {
        public bool ConflictOnSave { get; set; }

        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) =>
            ConflictOnSave
                ? throw new DbUpdateConcurrencyException("The role changed.")
                : base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
}
