using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("bound")]
    [InlineData("active")]
    public async Task Cutover_preserves_the_acknowledged_edit_and_rechecks_adopted_row_ownership(string order)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == id, Ct);
        await MigrateExpansionAsync(db);
        await InsertOldShapeAsync(db, form.ActiveDefinitionId!.Value, 103);
        await using var old = new LegacyDefinitionContext(host.Database);
        var read = await old.Set<LegacyDefinition>().SingleAsync(d => d.Id == 103, Ct);
        if (order == "before")
        {
            await SaveOldModelAsync(old, read);
        }
        var head = FormDraft.ForLegacyUpgrade(form);
        db.FormDrafts.Add(head);
        db.FormDraftOperations.AddRange(head.Adopt(await db.FormDefinitions.SingleAsync(d => d.Id == 103, Ct)));
        await db.SaveChangesAsync(Ct);
        await ChangeAfterAdoptionAsync(db, head, order);
        if (order != "before")
        {
            await SaveOldModelAsync(old, read);
        }
        var journal = await db.FormDraftOperations.AsNoTracking().Where(d => d.FormId == id).OrderBy(d => d.Version)
            .Select(d => d.Payload).ToListAsync(Ct);

        await db.Database.MigrateAsync(Ct);

        await AssertCutoverCopiesAsync(db, (id, form.ActiveDefinitionId.Value, order), journal);
    }

    private static async Task ChangeAfterAdoptionAsync(AppDbContext db, FormDraft head, string order)
    {
        if (order == "bound")
        {
            db.Submissions.Add(Submission.Create(new(head.TenantId, head.FormId, 103, "{}")));
        }
        if (order == "active")
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Forms\" SET \"ActiveDefinitionId\"=103 WHERE \"Id\"={head.FormId}", Ct);
        }
        if (order == "after")
        {
            db.FormDraftOperations.AddRange(head.Replace("""{"title":"Newer author work"}""", DraftWrite.System(DateTime.UtcNow)));
        }
        await db.SaveChangesAsync(Ct);
    }

    private static async Task AssertCutoverCopiesAsync(AppDbContext db, (long Form, long Original, string Order) key, List<string> journal)
    {
        db.ChangeTracker.Clear();
        var addressed = await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).SingleAsync(d => d.Id == 103, Ct);
        addressed.JsonData.Should().Contain("acknowledged");
        var head = await db.FormDrafts.SingleAsync(d => d.FormId == key.Form, Ct);
        var tape = await db.FormDraftOperations.Where(d => d.FormId == key.Form).OrderBy(d => d.Version).Select(d => d.Payload).ToListAsync(Ct);
        tape.Should().Equal(journal);
        addressed.IsDeleted.Should().Be(key.Order == "before");
        if (key.Order == "before")
        {
            head.JsonData.Should().Contain("acknowledged");
        }
        if (key.Order == "after")
        {
            head.JsonData.Should().Contain("Newer author work");
        }
        if (key.Order is "bound" or "active")
        {
            addressed.Number.Should().NotBeNull();
        }
        var pointer = await db.Forms.Where(f => f.Id == key.Form).Select(f => f.ActiveDefinitionId).SingleAsync(Ct);
        pointer.Should().Be(key.Order == "active" ? 103 : key.Original);
        TestContext.Current.TestOutputHelper!.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            key.Order,
            key.Form,
            pointer,
            addressed.Id,
            addressed.IsDeleted,
            addressed.IsDraft,
            addressed.Number,
            addressed.JsonData,
            addressed.ContentHash,
            head = head.JsonData,
            journal = tape
        }));
    }
}
