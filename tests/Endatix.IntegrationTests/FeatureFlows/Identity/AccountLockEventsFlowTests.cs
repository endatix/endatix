using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Querying;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Users;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
        Assert.Null(await LockoutEndAsync(host.Services, creator.Id, ct));
    }

    [Fact]
    public async Task An_unlock_whose_event_cannot_be_saved_leaves_the_user_locked()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, "user.unlocked");
        var world = await host.PrepareWorldAsync(_world, ct);
        var creator = world.Tenants[0].Creator;
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using (var locked = await admin.PostAsync($"/api/users/{creator.Id}/lockout", content: null, ct))
        {
            locked.EnsureSuccessStatusCode();
        }

        // Act
        using var response = await admin.PostAsync($"/api/users/{creator.Id}/unlock", content: null, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.NotNull(await LockoutEndAsync(host.Services, creator.Id, ct));
    }

    [Fact]
    public async Task A_lock_retried_after_its_event_save_failed_records_one_event()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new OutboxRefusingWebHost(fixture, "user.locked_out", transient: true);
        var world = await host.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        var since = DateTime.UtcNow.AddSeconds(-1);

        // Act
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/lockout", ct);

        // Assert
        var row = await SingleRowAsync(world, "user.locked_out", tenant.Creator.Id, since);
        AssertRecorded(row, tenant, since);
        Assert.NotNull(await LockoutEndAsync(host.Services, tenant.Creator.Id, ct));
    }

    [Fact]
    public async Task A_lock_rerun_after_its_commit_reply_was_lost_records_one_event()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        // No outbox row is refused here; only the first commit's reply is lost.
        await using var host = new OutboxRefusingWebHost(fixture, "none", transient: true);
        var world = await host.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        var since = DateTime.UtcNow.AddSeconds(-1);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        host.LoseNextCommitReply();

        // Act
        using var response = await admin.PostAsync($"/api/users/{tenant.Creator.Id}/lockout", content: null, ct);

        // Assert
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, host.LostCommitReplies);
        var row = await SingleRowAsync(world, "user.locked_out", tenant.Creator.Id, since);
        AssertRecorded(row, tenant, since);
    }

    [Fact]
    public async Task Locking_an_already_locked_user_ends_its_sessions_and_records_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        var since = DateTime.UtcNow.AddSeconds(-1);
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/lockout", ct);
        var stamp = await SecurityStampAsync(world.Services, tenant.Creator.Id, ct);

        // Act
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/lockout", ct);

        // Assert: the second lock rotated the stamp, and only the first lock is recorded.
        Assert.NotEqual(stamp, await SecurityStampAsync(world.Services, tenant.Creator.Id, ct));
        await SingleRowAsync(world, "user.locked_out", tenant.Creator.Id, since);
    }

    [Fact]
    public async Task Unlocking_a_user_who_was_never_locked_records_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        var since = DateTime.UtcNow.AddSeconds(-1);

        // Act
        await PostAsAdminAsync(world, $"/api/users/{tenant.Creator.Id}/unlock", ct);

        // Assert
        Assert.Empty(await RowsAsync(world, "user.unlocked", tenant.Creator.Id, since));
    }

    [Fact]
    public async Task A_lock_in_an_assumed_session_records_the_acting_administrator()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        const long actingAdministratorId = 4_242_424_242;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var tenant = world.Tenants[0];
        var since = DateTime.UtcNow.AddSeconds(-1);
        await using var scope = world.Services.CreateAsyncScope();
        var caller = tenant.Admin.Id.ToString(CultureInfo.InvariantCulture);
        var sut = ServiceFor(scope.ServiceProvider, tenant.Id, caller, actingAdministratorId);

        // Act
        var result = await sut.LockoutUserAsync(tenant.Creator.Id, ct);

        // Assert
        Assert.Equal(ResultStatus.Ok, result.Status);
        var row = await SingleRowAsync(world, "user.locked_out", tenant.Creator.Id, since);
        var actor = JsonNode.Parse(row.Payload)?["actorUserId"]?.GetValue<string>();
        Assert.Equal(actingAdministratorId.ToString(CultureInfo.InvariantCulture), actor);
    }

    [Fact]
    public async Task A_lock_in_a_tenant_without_its_row_changes_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        const long orphanTenantId = 987_654_321;
        var world = await fixture.PrepareWorldAsync(_world, ct);
        var userName = $"orphan-{Guid.NewGuid():N}";
        await fixture.Seed.SeedUserAsync(orphanTenantId, userName, $"{userName}@example.test", cancellationToken: ct);
        await using var scope = world.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var identity = services.GetRequiredService<AppIdentityDbContext>();
        var target = await identity.Users.SingleAsync(user => user.UserName == userName, ct);
        var sut = ServiceFor(services, orphanTenantId, callerId: "1");

        // Act
        var result = await sut.LockoutUserAsync(target.Id, ct);

        // Assert
        Assert.Equal(ResultStatus.NotFound, result.Status);
        Assert.Null(await LockoutEndAsync(world.Services, target.Id, ct));
    }

    private static AppUserService ServiceFor(
        IServiceProvider services,
        long tenantId,
        string callerId,
        long? actingAdministratorId = null) => new(
        services.GetRequiredService<UserManager<AppUser>>(),
        new FixedTenant(tenantId),
        services.GetRequiredService<AppIdentityDbContext>(),
        services.GetRequiredService<AppDbContext>(),
        services.GetRequiredService<IEmailVerificationService>(),
        new FixedUser(callerId, actingAdministratorId),
        services.GetRequiredService<IRelationalSubstringLikeFilter>(),
        services.GetRequiredService<IAuthorizationCache>(),
        DispatchProxy.Create<IRoleManagementService, GrantingRoleGuards>(),
        services.GetRequiredService<IDateTimeProvider>(),
        services.GetRequiredService<ILogger<AppUserService>>());

    private static async Task<DateTimeOffset?> LockoutEndAsync(IServiceProvider services, long userId, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await identity.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId)
            .Select(user => user.LockoutEnd)
            .SingleAsync(ct);
    }

    private static async Task PostAsAdminAsync(IntegrationTestWorld world, string path, CancellationToken ct)
    {
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var response = await admin.PostAsync(path, content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<string?> SecurityStampAsync(IServiceProvider services, long userId, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await identity.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId)
            .Select(user => user.SecurityStamp)
            .SingleAsync(ct);
    }

    private static async Task<RecordedRow> SingleRowAsync(
        IntegrationTestWorld world,
        string eventType,
        long userId,
        DateTime since) =>
        Assert.Single(await RowsAsync(world, eventType, userId, since));

    private static async Task<List<RecordedRow>> RowsAsync(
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
        return rows.Where(row => JsonNode.Parse(row.Payload)?["userId"]?.GetValue<string>() == userIdText).ToList();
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

    /// <summary>Role guards that let the caller act; every other role operation is out of scope here.</summary>
    public class GrantingRoleGuards : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name.StartsWith("EnsureCurrentUser", StringComparison.Ordinal)
                ? Task.FromResult(Result.Success())
                : throw new NotSupportedException(targetMethod.Name);
    }

    private sealed class FixedTenant(long tenantId) : ITenantContext
    {
        public long TenantId => tenantId;
    }

    /// <summary>A signed-in caller with the given id and, in an assumed session, the acting administrator.</summary>
    private sealed class FixedUser(string userId, long? actorUserId) : IUserContext
    {
        public bool IsAnonymous => false;

        public bool IsAuthenticated => true;

        public User? GetCurrentUser() => null;

        public string? GetCurrentUserId() => userId;

        public long? GetActorUserId() => actorUserId;

        public string? GetSessionStamp() => null;
    }
}
