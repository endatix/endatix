using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    [Fact]
    public async Task Cutover_reserves_a_deleted_number_without_a_receipt()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var original = (await db.Forms.SingleAsync(f => f.Id == form, Ct)).ActiveDefinitionId!.Value;
        await MigrateExpansionAsync(db);
        await InsertOldShapeAsync(db, original, 101);
        await InsertOldShapeAsync(db, original, 102);
        await InsertOldShapeAsync(db, original, 109);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\"=2,\"IsDeleted\"={true} WHERE \"Id\"=101", Ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\"=9,\"IsDeleted\"={true} WHERE \"Id\"=109", Ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Forms\" SET \"ActiveDefinitionId\"=102 WHERE \"Id\"={form}", Ct);

        // This verifies the physical allocation only. A receipt-free row has no read history.
        var (Conflicts, HiddenNumbers) = await PreflightAsync(db);
        Conflicts.Should().BeEmpty();
        HiddenNumbers.Should().Equal(2L, 9L);
        await db.Database.MigrateAsync(Ct);

        var rows = await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).AsNoTracking()
            .Where(d => d.FormId == form).ToDictionaryAsync(d => d.Id, Ct);
        rows[original].Number.Should().Be(1);
        rows[101].IsDeleted.Should().BeTrue();
        rows[101].Number.Should().Be(2);
        rows[102].Number.Should().Be(3);
        rows[109].Number.Should().Be(9);
        (await db.Forms.AsNoTracking().SingleAsync(f => f.Id == form, Ct)).ActiveDefinitionId.Should().Be(102);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cutover_leaves_a_cross_id_receipt_conflict_for_reconciliation(bool bothReceipted, bool script)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == id, Ct);
        var (previous, target) = await MigrateExpansionAsync(db);
        await InsertOldShapeAsync(db, form.ActiveDefinitionId!.Value, 101);
        await InsertOldShapeAsync(db, form.ActiveDefinitionId.Value, 102);
        if (bothReceipted)
        {
            await RecordUnchangedAsync(db, form, (101, 2));
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\"=2,\"IsDeleted\"={true} WHERE \"Id\"=101", Ct);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Forms\" SET \"ActiveDefinitionId\"=102 WHERE \"Id\"={id}", Ct);
        db.ChangeTracker.Clear();
        form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == id, Ct);
        var receipt = await RecordUnchangedAsync(db, form, (102, 2));
        var (Conflicts, HiddenNumbers) = await PreflightAsync(db);
        Conflicts.Should().Equal(101L, 102L);

        var migrator = db.GetService<IMigrator>();
        var migration = () => script ? ExecuteCutoverScriptAsync(db, migrator.GenerateScript(previous, target, MigrationsSqlGenerationOptions.Idempotent))
            : db.Database.MigrateAsync(Ct);
        var failure = await migration.Should().ThrowAsync<System.Data.Common.DbException>();
        failure.Which.Message.Should().Contain("claimed by different definition IDs");
        (await db.Database.GetAppliedMigrationsAsync(Ct)).Should().NotContain(target);
        await AssertClaimsPreservedAsync(db, id, (receipt.Id, bothReceipted));
    }

    private static async Task AssertClaimsPreservedAsync(AppDbContext db, long id, (long ReceiptId, bool BothReceipted) expected)
    {
        var stored = await db.FormPublications.Where(p => p.FormId == id).OrderBy(p => p.DefinitionId)
            .Select(p => new { p.Id, p.DefinitionId, p.DefinitionNumber }).ToListAsync(Ct);
        stored.Select(p => p.DefinitionId).Should().Equal(expected.BothReceipted ? [101L, 102L] : [102L]);
        stored.Should().OnlyContain(p => p.DefinitionNumber == 2);
        stored.Last().Id.Should().Be(expected.ReceiptId);
        var rows = await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).AsNoTracking()
            .Where(d => d.FormId == id).ToDictionaryAsync(d => d.Id, Ct);
        rows[101].Number.Should().Be(expected.BothReceipted ? null : 2L);
        rows[102].Number.Should().BeNull();
        (await db.Forms.AsNoTracking().SingleAsync(f => f.Id == id, Ct)).ActiveDefinitionId.Should().Be(102);
    }
}
