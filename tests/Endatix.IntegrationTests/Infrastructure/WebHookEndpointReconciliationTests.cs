using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed partial class WebHookEndpointReconciliationTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string BEFORE = "https://before.invalid/forms";
    private const string AFTER = "https://after.invalid/forms";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Old_writer_waits_for_projection_commit(bool formSettings)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        var tenant = world.Tenants.Single().Id;
        var gate = new AppCommandGate();
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.ConfigureDbContext<IntegrationsPostgreSqlDbContext>(o => o.AddInterceptors(gate));
            s.ConfigureDbContext<IntegrationsSqlServerDbContext>(o => o.AddInterceptors(gate));
        }));
        await using var scope = host.Services.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await SeedOwnerAsync(writer, tenant, formSettings);
        await writer.Database.OpenConnectionAsync(Ct);
        var session = await SessionAsync(writer);
        await using var runner = host.Services.CreateAsyncScope();
        var reconciliation = runner.ServiceProvider.GetRequiredService<EndpointOwnerReconciliation>();
        using var pause = gate.PauseAtCommitAfter(EndpointInsert());
        var first = reconciliation.ReconcileAsync(owner, Ct);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var write = ChangeOwnerAsync(writer, owner);
        await using var observer = host.Services.CreateAsyncScope();
        await WaitForBlockedSessionAsync(observer.ServiceProvider.GetRequiredService<AppDbContext>(), session, write);
        pause.Release();
        Assert.True(await first);
        await write;
        var db = runner.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var rows = db.Endpoints.Where(e => e.TenantId == tenant && e.FormId == owner.FormId);
        Assert.Equal(BEFORE, await rows.Select(e => e.Url).SingleAsync(Ct));
        Assert.True(await reconciliation.ReconcileAsync(owner, Ct));
        Assert.Equal(AFTER, await rows.Select(e => e.Url).SingleAsync(Ct));
    }

    [Fact]
    public async Task Unreadable_owner_retains_existing_rows_and_does_not_prevent_other_imports()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var scope = world.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var tenant = world.Tenants.Single().Id;
        var owner = await SeedOwnerAsync(app, tenant, false);
        var reconcile = scope.ServiceProvider.GetRequiredService<EndpointOwnerReconciliation>();
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));
        var original = await db.Endpoints.AsNoTracking().SingleAsync(e => e.TenantId == tenant && e.FormId == null, Ct);
        var settings = await app.TenantSettings.SingleAsync(t => t.TenantId == tenant, Ct);
        app.Entry(settings).Property(t => t.WebHookSettingsJson).CurrentValue = """{"Events":{"FormCreated":{"WebHookEndpoints":"invalid-example"}}}""";
        await app.SaveChangesAsync(Ct);
        var other = await SeedOwnerAsync(app, tenant, true);
        using var capture = new CapturingLoggerProvider();
        using var logging = LoggerFactory.Create(b => b.AddProvider(capture));
        var migration = new EndpointBackfill(scope.ServiceProvider.GetRequiredService<EndpointOwnerScan>(), reconcile,
            logging.CreateLogger<EndpointBackfill>());

        await migration.RunAsync(Ct);

        var unchanged = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == original.Id, Ct);
        Assert.Equal(original.Version, unchanged.Version);
        Assert.True(unchanged.CustomHeadersCiphertext == original.CustomHeadersCiphertext);
        Assert.Equal(BEFORE, unchanged.Url);
        Assert.True(await db.Endpoints.AnyAsync(e => e.TenantId == tenant && e.FormId == other.FormId, Ct));
        var (Level, Message) = Assert.Single(capture.Entries);
        Assert.Equal(LogLevel.Warning, Level);
        Assert.Contains($"tenant {tenant}", Message);
        Assert.DoesNotContain("invalid-example", Message);
    }

    private static async Task<EndpointOwner> SeedOwnerAsync(AppDbContext db, long tenant, bool formSettings)
    {
        if (formSettings)
        {
            var form = Form.Create(new(tenant, "Race fixture"));
            form.UpdateWebHookSettings(Settings(BEFORE));
            db.Forms.Add(form);
            await db.SaveChangesAsync(Ct);
            return new(tenant, form.Id);
        }
        var row = await db.TenantSettings.SingleOrDefaultAsync(t => t.TenantId == tenant, Ct)
            ?? db.TenantSettings.Add(new(tenant)).Entity;
        row.UpdateWebHookSettings(Settings(BEFORE));
        await db.SaveChangesAsync(Ct);
        return new(tenant, null);
    }

    private static async Task ChangeOwnerAsync(AppDbContext db, EndpointOwner owner)
    {
        if (owner.FormId is { } id)
        {
            (await db.Forms.SingleAsync(f => f.Id == id, Ct)).UpdateWebHookSettings(Settings(AFTER));
        }
        else
        {
            (await db.TenantSettings.SingleAsync(t => t.TenantId == owner.TenantId, Ct)).UpdateWebHookSettings(Settings(AFTER));
        }
        await db.SaveChangesAsync(Ct);
    }

    private static WebHookConfiguration Settings(string url) => new()
    {
        Events = { ["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url }] } }
    };

    private static Task<int> SessionAsync(DbContext db) => db.Database.IsNpgsql()
        ? db.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(Ct)
        : db.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync(Ct);

    private static async Task WaitForBlockedSessionAsync(AppDbContext observer, int pid, Task operation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var blocked = observer.Database.IsNpgsql()
            ? observer.Database.SqlQuery<int>($"SELECT cardinality(pg_blocking_pids({pid})) AS \"Value\"")
            : observer.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE session_id={pid} AND blocking_session_id>0");
        while (await blocked.SingleAsync(timeout.Token) == 0)
        {
            Assert.False(operation.IsCompleted, "The operation finished instead of waiting for the owner's lock.");
            await Task.Delay(25, timeout.Token);
        }
    }

    [GeneratedRegex(@"INSERT\s+INTO\s+.*WebHookEndpoints", RegexOptions.IgnoreCase)]
    private static partial Regex EndpointInsert();
}
