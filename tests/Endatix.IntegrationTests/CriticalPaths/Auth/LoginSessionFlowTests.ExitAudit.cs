using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class LoginSessionFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exit_records_the_original_context_after_the_assumed_tenant_disappears(bool softDelete)
    {
        var world = await PrepareAsync();
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var target = new Tenant("Temporary target", "ea7rt3pn");
        db.Add(target);
        await db.SaveChangesAsync(Ct);
        using var client = world.AnonymousClient();
        var home = await LoginAsync(client, world);
        using var entered = await PostAsync(client, new("assume-tenant", new { tenantId = target.Id }), home.AccessToken);
        var assumed = await ReadPairAsync(entered);
        var row = db.Set<Tenant>().Where(tenant => tenant.Id == target.Id);
        if (softDelete)
        {
            await row.ExecuteUpdateAsync(update => update.SetProperty(tenant => tenant.IsDeleted, true), Ct);
        }
        else
        {
            await row.ExecuteDeleteAsync(Ct);
        }

        var previous = await db.OutboxMessages.MaxAsync(message => message.Id, Ct);

        using var response = await PostAsync(client, new("exit-assume"), assumed.AccessToken);
        await RotateAsync(client, await ReadPairAsync(response));

        var audit = await db.OutboxMessages.SingleAsync(message =>
            message.Id > previous && message.EventType == "tenant.context.changed", Ct);
        using var payload = JsonDocument.Parse(audit.Payload);
        Assert.Equal("exited", payload.RootElement.GetProperty("changeKind").GetString());
        Assert.Equal(target.Id.ToString(), payload.RootElement.GetProperty("fromTenantId").GetString());
        Assert.Equal(world.Tenants[0].Id.ToString(), payload.RootElement.GetProperty("toTenantId").GetString());
        Assert.Equal(world.Tenants[0].PlatformAdmin.Id.ToString(), payload.RootElement.GetProperty("actorUserId").GetString());
    }
}
