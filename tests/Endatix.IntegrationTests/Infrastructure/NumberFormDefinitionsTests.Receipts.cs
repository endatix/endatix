using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    [Fact]
    public async Task Cutover_preserves_receipted_ordinals_between_equal_time_legacy_rows()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == id, Ct);
        await MigrateExpansionAsync(db);
        var active = form.ActiveDefinitionId!.Value;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"Number\"=3 WHERE \"Id\"={active}", Ct);
        foreach (var late in new long[] { 101, 102, 103, 104 })
        {
            await InsertOldShapeAsync(db, active, late);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"IsDraft\"={false} WHERE \"FormId\"={id}", Ct);
        await db.Database.ExecuteSqlRawAsync("UPDATE \"FormDefinitions\" SET \"Number\"=6, \"PublishedFromDraftVersion\"=2 WHERE \"Id\"=104", Ct);
        await RecordUnchangedAsync(db, form, (102, 5));

        await db.Database.MigrateAsync(Ct);

        var numbers = await db.FormDefinitions.Where(d => d.FormId == id && d.Id <= 104)
            .OrderBy(d => d.Id).Select(d => d.Number).ToListAsync(Ct);
        numbers.Should().Equal(4L, 5L, 7L, 6L);
    }

    private static async Task<FormPublication> RecordUnchangedAsync(AppDbContext db, Form form, (long Id, int Number) version)
    {
        // The receipt describes the selection at publication time, not today's pointer.
        var historical = await db.Forms.AsNoTracking().SingleAsync(f => f.Id == form.Id && f.TenantId == form.TenantId, Ct);
        var definition = await db.FormDefinitions.AsNoTracking().SingleAsync(d =>
            d.Id == version.Id && d.FormId == form.Id && d.TenantId == form.TenantId, Ct);
        historical.AddFormDefinition(definition, isActive: false);
        historical.SetActiveFormDefinition(definition);
        var receipt = new FormPublication(new(form.TenantId, form.Id, Actor.System), FormDraft.ForLegacyUpgrade(historical), new("keep_all", null, []));
        receipt.BeginCheck();
        receipt.FinishCheck(new FormCheckReport("0", receipt.ContentHash, "pass", []));
        receipt.RecordActiveCommit(historical, version.Number, unchanged: true);
        receipt.Complete();
        receipt.Id = version.Id;
        // The cutover's malformed-history tests seed the physical expansion layout.
        // Today's entity mapping includes fields that do not exist until later migrations.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "FormPublications" ("Id", "FormId", "TenantId", "DraftVersion", "JsonData", "ContentHash",
                "AcknowledgedFindings", "RequestedBy_Kind", "Status", "RequestedAt", "CreatedAt", "IsDeleted",
                "DefinitionId", "DefinitionNumber", "Outcome", "CommittedAt", "CompletedAt")
            VALUES ({receipt.Id}, {receipt.FormId}, {receipt.TenantId}, {receipt.DraftVersion}, {receipt.JsonData}, {receipt.ContentHash},
                {receipt.AcknowledgedFindings}, {receipt.RequestedBy.Kind}, {receipt.Status}, {receipt.RequestedAt}, {receipt.RequestedAt}, {false},
                {receipt.DefinitionId}, {receipt.DefinitionNumber}, {receipt.Outcome}, {receipt.CommittedAt}, {receipt.CompletedAt})
            """, Ct);
        return receipt;
    }
}
