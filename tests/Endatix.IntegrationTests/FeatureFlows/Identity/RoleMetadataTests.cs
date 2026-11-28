using System.Net;
using System.Net.Http.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Identity;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class RoleMetadataTests(EndatixIntegrationWebHostFixture fixture)
{
    [Fact]
    public async Task Updating_role_metadata_preserves_retained_grant_records()
    {
        var ct = TestContext.Current.CancellationToken;
        const string roleName = "Designers";
        string[] permissions = [Actions.Forms.View, Actions.Forms.Create];
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        var tenantId = world.Tenants[0].Id;
        await world.Seed.SeedRoleAsync(tenantId, roleName, ct);
        await world.Seed.SeedRolePermissionsAsync(tenantId, roleName, permissions, ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var role = await db.Roles.SingleAsync(r => r.Name == roleName && r.TenantId == tenantId, ct);
        var grants = db.RolePermissions.Where(g => g.RoleId == role.Id);
        var limited = await grants.SingleAsync(g => g.Permission.Name == Actions.Forms.View, ct);
        var inactive = await grants.SingleAsync(g => g.Permission.Name == Actions.Forms.Create, ct);
        var deadline = DateTime.UtcNow.Date.AddDays(1);
        limited.SetExpiration(deadline);
        inactive.Revoke();
        await db.SaveChangesAsync(ct);

        using var reply = await admin.PutAsJsonAsync($"/api/roles/{roleName}",
            new { description = "Revised description", permissions }, ct);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var saved = await grants.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        Assert.Equal(deadline, saved[limited.Id].ExpiresAt);
        Assert.False(saved[inactive.Id].IsActive);
        Assert.Equal("Revised description", await db.Roles.Where(r => r.Id == role.Id).Select(r => r.Description).SingleAsync(ct));
    }
}
