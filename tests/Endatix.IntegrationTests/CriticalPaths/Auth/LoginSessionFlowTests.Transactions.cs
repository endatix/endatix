extern alias EndatixWebHost;
using System.Data.Common;
using System.Net;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class LoginSessionFlowTests
{
    [Fact]
    public async Task Separate_stores_refuse_assume_and_exit_before_writing_and_preserve_both_clients()
    {
        // Arrange: establish an assumed login before moving the application's audit store.
        var world = await PrepareAsync();
        using var shared = world.AnonymousClient();
        var home = await LoginAsync(shared, world);
        var other = await LoginAsync(shared, world);
        var target = new { tenantId = world.Tenants[1].Id };
        using var transition = await PostAsync(shared, new("assume-tenant", target), other.AccessToken);
        var assumed = await ReadPairAsync(transition);
        await using var separate = new DatabaseInfrastructureFixture();
        await separate.InitializeAsync();
        await using var host = AlternateAppStore(separate.ConnectionString);
        await AddTargetIfMissingAsync(host.Services, world.Tenants[1].Id);
        using var client = host.CreateClient();
        var audits = await AuditCountAsync(host.Services);
        var originalAudits = await AuditCountAsync(world.Services);

        // Act
        using var enter = await PostAsync(client, new("assume-tenant", target), home.AccessToken);
        using var exit = await PostAsync(client, new("exit-assume"), assumed.AccessToken);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, enter.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, exit.StatusCode);
        Assert.Equal(audits, await AuditCountAsync(host.Services));
        Assert.Equal(originalAudits, await AuditCountAsync(world.Services));
        await RotateAsync(client, home);
        var stillAssumed = await RotateAsync(client, assumed);
        using var logout = await PostAsync(client, new("logout"), stillAssumed.AccessToken);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        await LoginAsync(client, world);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Equivalent_database_confirms_a_commit_with_or_without_configured_retries(bool retry)
    {
        // Arrange
        var world = await PrepareAsync();
        var fault = new LostCommitAcknowledgement();
        await using var host = AlternateAppStore(fixture.Database.ConnectionString + ";Application Name=SessionTransitionTest",
            new AuditFault(fault, retry));
        using var client = host.CreateClient();
        var home = await LoginAsync(client, world);
        var before = await AuditCountAsync(host.Services);
        fault.Armed = true;

        // Act
        using var transition = await PostAsync(client, new("assume-tenant", new { tenantId = world.Tenants[1].Id }), home.AccessToken);
        var assumed = await ReadPairAsync(transition);

        // Assert
        Assert.Equal(before + 1, await AuditCountAsync(host.Services));
        Assert.False(fault.Armed);
        await RotateAsync(client, assumed);
    }

    private sealed record AuditFault(IInterceptor Interceptor, bool Retry);

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<EndatixWebHost::Program> AlternateAppStore(string connection, AuditFault? fault = null)
    {
        var factory = (EndatixWebApplicationFactory)fixture.Factory;
        return factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>(options => ConfigureAuditStore(options, connection, fault))));
    }

    private void ConfigureAuditStore(DbContextOptionsBuilder options, string connection, AuditFault? fault)
    {
        if (fixture.Provider == TestDatabaseProvider.PostgreSql)
        {
            options.UseNpgsql(connection, config => { if (fault?.Retry == true) { config.EnableRetryOnFailure(); } });
        }
        else
        {
            options.UseSqlServer(connection, config => { if (fault?.Retry == true) { config.EnableRetryOnFailure(); } });
        }

        if (fault is not null)
        {
            options.AddInterceptors(fault.Interceptor);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_before_commit_rolls_back_the_audit_and_rotation(bool exit)
    {
        var world = await PrepareAsync();
        var fault = new BeforeCommitFault();
        var factory = (EndatixWebApplicationFactory)fixture.Factory;
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>(options =>
                options.LogTo(_ => fault.ThrowIfArmed(), [RelationalEventId.TransactionCommitting]))));
        using var client = host.CreateClient();
        var home = await LoginAsync(client, world);
        var enter = new AuthRequest("assume-tenant", new { tenantId = world.Tenants[1].Id });
        var source = home;
        if (exit)
        {
            using var entered = await PostAsync(client, enter, home.AccessToken);
            source = await ReadPairAsync(entered);
        }
        var before = await AuditCountAsync(host.Services);
        fault.Armed = true;

        using var rejected = await PostAsync(client, exit ? new("exit-assume") : enter, source.AccessToken);

        Assert.False(fault.Armed);
        Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
        Assert.Equal(before, await AuditCountAsync(host.Services));
        await RotateAsync(client, source);
    }

    private sealed class BeforeCommitFault
    {
        public bool Armed { get; set; }

        public void ThrowIfArmed()
        {
            if (Armed)
            {
                Armed = false;
                throw new InvalidOperationException("Synthetic failure before commit.");
            }
        }
    }

    private sealed class LostCommitAcknowledgement : DbTransactionInterceptor
    {
        internal bool Armed { get; set; }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                Armed = false;
                throw new TimeoutException("Synthetic lost commit acknowledgement.");
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Failed_enlistment_leaves_the_original_session_usable_and_returns_the_connection()
    {
        var world = await PrepareAsync();
        var fault = new FailFirstEnlistment();
        var factory = (EndatixWebApplicationFactory)fixture.Factory;
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppIdentityDbContext>(options => options.AddInterceptors(fault))));
        using var client = host.CreateClient();
        var home = await LoginAsync(client, world);
        var target = new AuthRequest("assume-tenant", new { tenantId = world.Tenants[1].Id });
        var before = await AuditCountAsync(host.Services);
        fault.Armed = true;

        using var refused = await PostAsync(client, target, home.AccessToken);

        Assert.False(fault.Armed);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(before, await AuditCountAsync(host.Services));
        var rotated = await RotateAsync(client, home);
        using var retried = await PostAsync(client, target, rotated.AccessToken);
        await RotateAsync(client, await ReadPairAsync(retried));
    }

    private sealed class FailFirstEnlistment : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public override DbTransaction TransactionUsed(DbConnection connection, TransactionEventData eventData, DbTransaction result)
        {
            if (Armed)
            {
                Armed = false;
                throw new NotSupportedException("Synthetic enlistment failure.");
            }
            return result;
        }
    }

    private static async Task<int> AuditCountAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages
            .CountAsync(message => message.EventType == "tenant.context.changed", Ct);
    }

    private static async Task AddTargetIfMissingAsync(IServiceProvider services, long tenantId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.Set<Tenant>().AnyAsync(tenant => tenant.Id == tenantId, Ct))
        {
            db.Add(new Tenant("Separate target", "wh7fnr3m") { Id = tenantId });
            await db.SaveChangesAsync(Ct);
        }
    }
}
