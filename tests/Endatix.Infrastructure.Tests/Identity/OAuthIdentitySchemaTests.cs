using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity;

public sealed class OAuthIdentitySchemaTests
{
    [Fact]
    public void Only_the_builtin_creator_has_an_explicit_product_api_grant()
    {
        Assert.Contains("access.apps.api", Endatix.Infrastructure.Identity.Authorization.PermissionBuilder.GetAllPermissions());
        var granted = SystemRole.AllSystemRoles.Where(role => role.Permissions.Contains("access.apps.api"));
        Assert.Equal([SystemRole.Creator], granted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenerateCreateScript_BothProviders_CreatePersistentProtocolStores(bool postgres)
    {
        // Arrange
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>();
        if (postgres)
        {
            options.UseNpgsql();
        }
        else
        {
            options.UseSqlServer();
        }
        using var db = new AppIdentityDbContext(options.Options);

        // Act
        var sql = db.Database.GenerateCreateScript();

        // Assert
        Assert.Contains("OpenIddictApplications", sql);
        Assert.Contains("OpenIddictAuthorizations", sql);
        Assert.Contains("OpenIddictTokens", sql);
        Assert.Contains("endatix-cli", sql);
        Assert.Contains("OAuthInteractions", sql);
        Assert.Contains("ept:device_authorization", sql);
        Assert.Contains("RequestedScopeText", sql);
        Assert.Contains("ApprovedScopeText", sql);
        Assert.Contains("scp:webhooks:manage", sql);
    }
}
