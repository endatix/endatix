using System.Net;
using Endatix.Api.Builders;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using FastEndpoints;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P0")]
public sealed class PublishPermissionFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    [Fact]
    public async Task Signed_in_creator_needs_publish_even_when_the_role_still_grants_edit()
    {
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: ct);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            new ApiConfigurationBuilder(services).ScanAssemblies(typeof(PublishPermissionProbe).Assembly)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = creator.DefaultRequestHeaders.Authorization;
        using var allowed = await client.GetAsync("/api/test/publish-permission", ct);
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);

        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var creatorRoles = db.UserRoles.Where(row => row.UserId == world.Tenants[0].Creator.Id).Select(row => row.RoleId);
        var grants = db.RolePermissions.Where(row => creatorRoles.Contains(row.RoleId));
        var editGrant = await grants.SingleAsync(row => row.IsActive && row.Permission.Name == "forms.edit", ct);
        editGrant.Revoke();
        await db.SaveChangesAsync(ct);
        using var withoutEdit = await client.GetAsync("/api/test/publish-permission", ct);
        Assert.Equal(HttpStatusCode.NoContent, withoutEdit.StatusCode);

        editGrant.Grant();
        (await grants.SingleAsync(row => row.Permission.Name == "forms.publish", ct)).Revoke();
        await db.SaveChangesAsync(ct);

        using var denied = await client.GetAsync("/api/test/publish-permission", ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }
}

internal sealed class PublishPermissionProbe : EndpointWithoutRequest
{
    public override void Configure()
    {
        Get("test/publish-permission");
        Permissions(Actions.Forms.PUBLISH);
    }

    public override Task HandleAsync(CancellationToken ct) => Send.NoContentAsync(ct);
}
