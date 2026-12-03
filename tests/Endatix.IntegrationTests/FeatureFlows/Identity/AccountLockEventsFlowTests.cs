using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Identity;

/// <summary>
/// Locking or unlocking a user records who did it, to whom, in which tenant and when, as an outbox event that commits
/// with the lock itself.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class AccountLockEventsFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static readonly IntegrationWorldOptions _world =
        IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" };

    [Fact]
    public async Task Locking_a_user_records_the_administrator_the_user_and_the_tenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        var since = DateTime.UtcNow.AddSeconds(-1);

        // Act
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/lockout", ct);

        // Assert
        var row = await SingleRowAsync(world, "user.locked_out", tenant.Creator.Id, since);
        AssertRecorded(row, tenant, since);
    }

    [Fact]
    public async Task Unlocking_a_user_records_the_administrator_the_user_and_the_tenant()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/lockout", ct);
        var since = DateTime.UtcNow.AddSeconds(-1);

        // Act
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/unlock", ct);

        // Assert
        var row = await SingleRowAsync(world, "user.unlocked", tenant.Creator.Id, since);
        AssertRecorded(row, tenant, since);
    }

    [Fact]
    public async Task A_lock_whose_event_cannot_be_saved_leaves_the_user_unlocked()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, "user.locked_out");
        var world = await host.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);

        // Act
        using var response = await admin.PostAsync($"/api/users/{creator.Id}/lockout", content: null, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        await using var scope = host.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var lockoutEnd = await identity.Users.IgnoreQueryFilters()
            .Where(user => user.Id == creator.Id)
            .Select(user => user.LockoutEnd)
            .SingleAsync(ct);
        Assert.Null(lockoutEnd);
    }

    private static async Task PostAsAdminAsync(IntegrationTestWorld world, string path, CancellationToken ct)
    {
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync(path, content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<RecordedRow> SingleRowAsync(
        IntegrationTestWorld world,
        string eventType,
        long userId,
        DateTime since)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = world.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await app.OutboxMessages
            .AsNoTracking()
            .Where(message => message.EventType == eventType && message.OccurredAt >= since)
            .Select(message => new RecordedRow(message.TenantId, message.OccurredAt, message.Payload))
            .ToListAsync(ct);

        // The payload is jsonb on PostgreSQL, so it is matched here rather than in the query.
        var userIdText = userId.ToString(CultureInfo.InvariantCulture);
        return Assert.Single(rows, row => JsonNode.Parse(row.Payload)?["userId"]?.GetValue<string>() == userIdText);
    }

    private static void AssertRecorded(RecordedRow row, SeededTenant tenant, DateTime since)
    {
        var payload = JsonNode.Parse(row.Payload)!;
        Assert.NotEqual(0, row.TenantId);
        Assert.Equal(tenant.Id, row.TenantId);
        Assert.Equal(tenant.Admin.Id.ToString(CultureInfo.InvariantCulture), payload["actorUserId"]?.GetValue<string>());
        Assert.Equal(tenant.Id.ToString(CultureInfo.InvariantCulture), payload["tenantId"]?.GetValue<string>());
        Assert.InRange(row.OccurredAt, since, DateTime.UtcNow.AddSeconds(1));
    }

    private sealed record RecordedRow(long TenantId, DateTime OccurredAt, string Payload);
}
