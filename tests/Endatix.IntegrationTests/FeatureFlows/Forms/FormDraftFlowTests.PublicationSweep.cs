using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Which unfinished publications the sweep dispatches. Each test works in a transaction it never commits.</summary>
public sealed partial class FormDraftFlowTests
{
    private const int SWEEP_PAGE = 50;

    [Fact]
    public async Task The_sweep_skips_a_publication_whose_form_is_deleted()
    {
        // Arrange
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Cancellation);
        var tenant = await AddTenantAsync(db);
        var orphan = await AddCheckAsync(db, tenant, await AddFormAsync(db, tenant, deleted: true));
        var valid = await AddCheckAsync(db, tenant, await AddFormAsync(db, tenant));

        // Act
        var dispatched = await SweepAsync(db);

        // Assert
        Assert.Contains(new PublicationKey(tenant, valid.FormId, valid.Id), dispatched);
        Assert.DoesNotContain(dispatched, key => key.Id == orphan.Id);
    }

    [Fact]
    public async Task The_sweep_skips_a_publication_whose_form_belongs_to_another_tenant()
    {
        // Arrange: the foreign key refuses such a row, so suspend it until the rollback.
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Cancellation);
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer()
            ? "ALTER TABLE FormPublications NOCHECK CONSTRAINT FK_FormPublications_Form"
            : """ALTER TABLE "FormPublications" DROP CONSTRAINT "FK_FormPublications_Form" """, Cancellation);
        var tenant = await AddTenantAsync(db);
        var form = await AddFormAsync(db, tenant);
        var orphan = await AddCheckAsync(db, await AddTenantAsync(db), form);
        var valid = await AddCheckAsync(db, tenant, form);

        // Act
        var dispatched = await SweepAsync(db);

        // Assert
        Assert.Contains(new PublicationKey(tenant, form, valid.Id), dispatched);
        Assert.DoesNotContain(dispatched, key => key.Id == orphan.Id);
    }

    [Fact]
    public async Task The_sweep_passes_a_full_page_without_forms_and_reaches_the_publication_after_it()
    {
        // Arrange: enough orphans in a row to fill one page wherever other tests' rows make the pages start.
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Cancellation);
        var tenant = await AddTenantAsync(db);
        var deleted = await AddFormAsync(db, tenant, deleted: true);
        var orphans = Enumerable.Range(0, (2 * SWEEP_PAGE) - 1).Select(_ => CheckOf(tenant, deleted)).ToList();
        db.AddRange(orphans);
        await db.SaveChangesAsync(Cancellation);
        var valid = await AddCheckAsync(db, tenant, await AddFormAsync(db, tenant));
        Assert.True(valid.Id > orphans.Max(o => o.Id), "The valid publication must come after the orphans.");

        // Act
        var dispatched = await SweepAsync(db);

        // Assert
        Assert.Single(dispatched, key => key.Id == valid.Id);
        Assert.DoesNotContain(dispatched, key => key.FormId == deleted);
    }

    /// <summary>Runs one sweep on <paramref name="db"/>, so it sees the open transaction, and returns what it dispatched.
    /// A sweep that does not end within 30 seconds is canceled, which fails the test.</summary>
    private static async Task<List<PublicationKey>> SweepAsync(AppDbContext db)
    {
        var recorded = new RecordingDispatch();
        await using var services = new ServiceCollection().AddSingleton<IPublicationDispatch>(recorded).BuildServiceProvider();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        var sweep = new PublicationSweep(db, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PublicationSweep>.Instance);
        await sweep.SweepAsync(patience.Token);
        return recorded.Keys;
    }

    private static async Task<long> AddTenantAsync(AppDbContext db)
    {
        var tenant = new Tenant("Sweep", Guid.NewGuid().ToString("N")[..8]);
        db.Add(tenant);
        await db.SaveChangesAsync(Cancellation);
        return tenant.Id;
    }

    private static async Task<long> AddFormAsync(AppDbContext db, long tenant, bool deleted = false)
    {
        var form = Form.Create(new FormCreateArgs(tenant, "Sweep"));
        db.Add(form);
        await db.SaveChangesAsync(Cancellation);
        await db.Forms.Where(f => f.Id == form.Id).ExecuteUpdateAsync(set => set.SetProperty(f => f.IsDeleted, deleted), Cancellation);
        return form.Id;
    }

    private static async Task<FormPublication> AddCheckAsync(AppDbContext db, long tenant, long form)
    {
        var publication = CheckOf(tenant, form);
        db.Add(publication);
        await db.SaveChangesAsync(Cancellation);
        return publication;
    }

    // A check run: a form can have many unfinished ones.
    private static FormPublication CheckOf(long tenant, long form) => new(new(tenant, form, Actor.System),
        FormDraft.ProjectLive(Form.Create(form, new FormCreateArgs(tenant, "Sweep"))), new PublicationOptions(null) { Mode = FormPublication.CHECK });

    private sealed class RecordingDispatch : IPublicationDispatch
    {
        internal List<PublicationKey> Keys { get; } = [];

        public Task AdvanceAsync(PublicationKey key, string status, CancellationToken ct)
        {
            Keys.Add(key);
            return Task.CompletedTask;
        }
    }
}
