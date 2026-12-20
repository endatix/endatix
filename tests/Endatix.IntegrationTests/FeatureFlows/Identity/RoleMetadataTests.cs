using System.Net;
using System.Net.Http.Json;
using Endatix.Api.Endpoints.Roles;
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
        var body = await reply.Content.ReadFromJsonAsync<UpdateRoleResponse>(ct);
        Assert.NotNull(body);
        Assert.Equal(role.Id.ToString(), body.Id);
        var saved = await grants.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        Assert.Equal(deadline, saved[limited.Id].ExpiresAt);
        Assert.False(saved[inactive.Id].IsActive);
        Assert.Equal("Revised description", await db.Roles.Where(r => r.Id == role.Id).Select(r => r.Description).SingleAsync(ct));
    }

    [Fact]
    public async Task Updating_role_keeps_a_time_limited_grant_removes_one_and_adds_one()
    {
        var ct = TestContext.Current.CancellationToken;
        const string roleName = "Curators";
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        var tenantId = world.Tenants[0].Id;
        await world.Seed.SeedRoleAsync(tenantId, roleName, ct);
        await world.Seed.SeedRolePermissionsAsync(tenantId, roleName, [Actions.Forms.View, Actions.Forms.Create], ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var role = await db.Roles.SingleAsync(r => r.Name == roleName && r.TenantId == tenantId, ct);
        var grants = db.RolePermissions.Where(g => g.RoleId == role.Id);
        var limited = await grants.SingleAsync(g => g.Permission.Name == Actions.Forms.View, ct);
        var deadline = DateTime.UtcNow.Date.AddDays(1);
        limited.SetExpiration(deadline);
        await db.SaveChangesAsync(ct);

        using var reply = await admin.PutAsJsonAsync($"/api/roles/{roleName}",
            new { description = "Curators", permissions = new[] { Actions.Forms.View, Actions.Forms.Edit } }, ct);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var body = await reply.Content.ReadFromJsonAsync<UpdateRoleResponse>(ct);
        Assert.NotNull(body);
        Assert.Equal(role.Id.ToString(), body.Id);
        var saved = await grants.AsNoTracking().Include(g => g.Permission).ToListAsync(ct);
        Assert.Equal([Actions.Forms.Edit, Actions.Forms.View], saved.Select(g => g.Permission.Name).Order());
        var kept = saved.Single(g => g.Permission.Name == Actions.Forms.View);
        Assert.Equal(limited.Id, kept.Id);
        Assert.Equal(deadline, kept.ExpiresAt);
        var added = saved.Single(g => g.Permission.Name == Actions.Forms.Edit);
        Assert.True(added.IsActive);
        Assert.Null(added.ExpiresAt);
    }

    [Fact]
    public async Task Updating_role_with_a_deleted_grant_grants_the_permission_again()
    {
        var ct = TestContext.Current.CancellationToken;
        const string roleName = "Archivists";
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        var tenantId = world.Tenants[0].Id;
        await world.Seed.SeedRoleAsync(tenantId, roleName, ct);
        await world.Seed.SeedRolePermissionsAsync(tenantId, roleName, [Actions.Forms.View], ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var role = await db.Roles.SingleAsync(r => r.Name == roleName && r.TenantId == tenantId, ct);
        var grants = db.RolePermissions.Where(g => g.RoleId == role.Id);
        var deleted = await grants.SingleAsync(ct);
        deleted.Delete();
        await db.SaveChangesAsync(ct);

        using var reply = await admin.PutAsJsonAsync($"/api/roles/{roleName}",
            new { description = "Archivists", permissions = new[] { Actions.Forms.View } }, ct);

        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        var body = await reply.Content.ReadFromJsonAsync<UpdateRoleResponse>(ct);
        Assert.NotNull(body);
        Assert.Equal(role.Id.ToString(), body.Id);
        var saved = await grants.AsNoTracking().SingleAsync(ct);
        Assert.False(saved.IsDeleted);
        Assert.True(saved.IsActive);
    }
}
