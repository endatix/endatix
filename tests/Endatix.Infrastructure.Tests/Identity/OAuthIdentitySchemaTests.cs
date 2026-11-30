using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Identity;

public sealed class OAuthIdentitySchemaTests
{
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
    }
}
