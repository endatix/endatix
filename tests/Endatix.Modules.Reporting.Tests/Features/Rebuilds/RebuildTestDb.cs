using Endatix.Core.Abstractions;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

/// <summary>
/// The Reporting context on the EF in-memory provider, for unit tests of rebuild code that reads and saves
/// <see cref="ReportingRebuild"/> rows. It keeps the shared mappings (concurrency tokens included) and leaves out the
/// provider ones, which only set column types and index filters. In-memory does not run ExecuteDelete or enforce the
/// one-unfinished index: the integration tests cover those.
/// </summary>
internal sealed class RebuildTestDb
{
    public const long TENANT_ID = SampleData.TENANT_ID;
    public const long FORM_ID = 100;

    /// <summary>Another tenant, whose rows a query naming <see cref="TENANT_ID"/> must not see.</summary>
    public const long OTHER_TENANT_ID = TENANT_ID + 1;

    private readonly string _name = Guid.NewGuid().ToString();

    public ReportingDbContextBase Open() =>
        new InMemoryReportingDbContext(
            new DbContextOptionsBuilder<InMemoryReportingDbContext>().UseInMemoryDatabase(_name).Options,
            Substitute.For<ITenantContext>());

    /// <summary>A scope factory whose scopes each get a fresh context on this database.</summary>
    public IServiceScopeFactory Scopes(Action<IServiceCollection>? configure = null)
    {
        ServiceCollection services = new();
        services.AddScoped(_ => Open());
        configure?.Invoke(services);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public async Task<ReportingRebuild> AddAsync(ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        await using var db = Open();
        db.ReportingRebuilds.Add(rebuild);
        await db.SaveChangesAsync(cancellationToken);
        return rebuild;
    }

    public async Task<ReportingRebuild> ReadAsync(long id, CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.ReportingRebuilds.AsNoTracking().SingleAsync(rebuild => rebuild.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<ReportingRebuild>> AllAsync(CancellationToken cancellationToken)
    {
        await using var db = Open();
        return await db.ReportingRebuilds.AsNoTracking().OrderBy(rebuild => rebuild.Id).ToListAsync(cancellationToken);
    }

    public static ReportingRebuild New(
        bool replace = false,
        bool force = false,
        IReadOnlyList<string>? scopes = null,
        long formId = FORM_ID,
        long? userId = null,
        long tenantId = TENANT_ID) =>
        ReportingRebuild.Start(new RebuildStart(
            tenantId, formId, replace, force, scopes ?? ReportingRebuildScopes.All, userId));

    /// <summary>A rebuild that stopped, so it resumes.</summary>
    public static ReportingRebuild Stopped(bool force = false, DateTime? at = null)
    {
        var rebuild = New(force: force);
        rebuild.Stop(at ?? DateTime.UtcNow);
        return rebuild;
    }

    /// <summary>A rebuild that walked its scopes and completed.</summary>
    public static ReportingRebuild Completed(
        IReadOnlyList<string>? scopes = null,
        DateTime? at = null,
        long formId = FORM_ID,
        long tenantId = TENANT_ID)
    {
        var rebuild = New(scopes: scopes, formId: formId, tenantId: tenantId);
        var now = at ?? DateTime.UtcNow;
        rebuild.BeginRunning(now);
        while (rebuild.Scope != ReportingRebuildScopes.Done)
        {
            if (rebuild.RecordPage(new RebuildPage(1, 0, [], null), now))
            {
                rebuild.EndScope(new RebuildRetry(0, 0, []), now);
            }
        }

        rebuild.Finish(null, now);
        return rebuild;
    }

    private sealed class InMemoryReportingDbContext(
        DbContextOptions<InMemoryReportingDbContext> options,
        ITenantContext tenantContext) : ReportingDbContextBase(options, tenantContext)
    {
        protected override string CoreSchema => "public";

        protected override void EnsureSupportedProvider()
        {
            // In-memory: the shared mappings are what these tests exercise.
        }

        protected override void ApplyProviderConfigurations(ModelBuilder modelBuilder)
        {
            // The provider mappings only set column types and index filters, which in-memory ignores.
        }
    }
}
