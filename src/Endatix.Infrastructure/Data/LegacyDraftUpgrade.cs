using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Data.Config;
using Endatix.Infrastructure.Features.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Data;

/// <summary>Only drafts present during the expand migration are eligible for cleanup. Older writers
/// may still create drafts afterwards. Deliberately no FK: this queue must not constrain them.</summary>
internal sealed record LegacyDraftUpgrade(long FormId, long DefinitionId);

[ApplyConfigurationFor<AppDbContext>]
internal sealed class LegacyDraftUpgradeConfiguration : IEntityTypeConfiguration<LegacyDraftUpgrade>
{
    public void Configure(EntityTypeBuilder<LegacyDraftUpgrade> builder) =>
        builder.ToTable("LegacyDraftUpgrades").HasKey(row => new { row.FormId, row.DefinitionId });
}

internal sealed partial class LegacyDraftUpgradeSeeder(AppDbContext db)
{
    internal static void Configure(DbContextOptionsBuilder options)
    {
        var previous = options.Options.FindExtension<CoreOptionsExtension>();
        options.UseSeeding((context, changed) =>
        {
            RunAsync((AppDbContext)context, CancellationToken.None).GetAwaiter().GetResult();
            previous?.Seeder?.Invoke(context, changed);
        });
        options.UseAsyncSeeding(async (context, changed, ct) =>
        {
            await RunAsync((AppDbContext)context, ct);
            if (previous?.AsyncSeeder is { } seed)
            {
                await seed(context, changed, ct);
            }
        });
    }

    private static async Task RunAsync(AppDbContext db, CancellationToken ct)
    {
        // EnsureCreated (including in-memory callers) has no migration history. A targeted
        // downgrade can also invoke EF's seeder after the upgrade queue has been dropped.
        if (!db.Database.IsRelational() || !(await db.Database.GetAppliedMigrationsAsync(ct))
            .Any(id => id.EndsWith("_NumberFormDefinitions", StringComparison.Ordinal)))
        {
            return;
        }
        // A migrator that applied pending DDL may have committed its transaction before seeding.
        // The row locks, adoption, outbox and queue removal must still share one transaction.
        await using var owned = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await new LegacyDraftUpgradeSeeder(db).DrainAsync(ct);
        if (owned is not null)
        {
            await owned.CommitAsync(ct);
        }
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        var pending = db.Set<LegacyDraftUpgrade>();
        while (await pending.OrderBy(row => row.FormId).Select(row => (long?)row.FormId).FirstOrDefaultAsync(ct) is long id)
        {
            await UpgradeFormAsync(id, ct);
            await pending.Where(row => row.FormId == id).ExecuteDeleteAsync(ct);
        }
    }

    private async Task UpgradeFormAsync(long id, CancellationToken ct)
    {
        await LockLegacyRowsAsync(id, ct);
        var form = await ReadOwnerAsync(id, ct);
        if (form is null)
        {
            return;
        }
        var batch = db.Set<LegacyDraftUpgrade>().Where(row => row.FormId == id);
        var drafts = await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .Where(row => row.FormId == id && row.TenantId == form.TenantId && row.IsDraft &&
                batch.Any(item => item.DefinitionId == row.Id))
            .OrderByDescending(row => row.ModifiedAt ?? row.CreatedAt).ThenByDescending(row => row.Id).ToListAsync(ct);
        await AdoptAsync(form, drafts, ct);
        await CleanAsync(form, drafts, ct);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    // Lock the actual parent and definition rows: a previous binary changes them without taking any application lock.
    private async Task LockLegacyRowsAsync(long id, CancellationToken ct)
    {
        var command = db.Database.IsSqlServer()
            ? (FormattableString)$"""
              SELECT Id FROM Forms WITH (UPDLOCK, INDEX(PK_Forms)) WHERE Id = {id};
              SELECT d.Id FROM FormDefinitions d WITH (UPDLOCK, FORCESEEK, INDEX(PK_FormDefinitions))
              JOIN (SELECT DefinitionId FROM LegacyDraftUpgrades WHERE FormId = {id}
                    UNION SELECT ActiveDefinitionId FROM Forms WHERE Id = {id}) targets ON targets.DefinitionId = d.Id
              WHERE d.FormId = {id};
              """
            : $"""
              SELECT "Id" FROM "Forms" WHERE "Id" = {id} FOR UPDATE;
              SELECT d."Id" FROM "FormDefinitions" d
              WHERE d."FormId" = {id} AND (d."Id" = (SELECT "ActiveDefinitionId" FROM "Forms" WHERE "Id" = {id})
                  OR EXISTS (SELECT 1 FROM "LegacyDraftUpgrades" u WHERE u."FormId" = {id} AND u."DefinitionId" = d."Id"))
              FOR UPDATE;
              """;
        await db.Database.ExecuteSqlInterpolatedAsync(command, ct);
    }

    private sealed record LegacyOwner(long Id, long TenantId, long Revision, long? ActiveDefinitionId, DateTime? ActiveEditedAt, string? ActiveJson);

    private Task<LegacyOwner?> ReadOwnerAsync(long id, CancellationToken ct) =>
        db.Forms.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant]).Where(f => f.Id == id)
            .Select(f => new LegacyOwner(f.Id, f.TenantId, f.Revision, f.ActiveDefinitionId,
                f.ActiveDefinition == null ? null : f.ActiveDefinition.ModifiedAt ?? f.ActiveDefinition.CreatedAt,
                f.ActiveDefinition == null ? null : f.ActiveDefinition.JsonData)).SingleOrDefaultAsync(ct);

    private async Task AdoptAsync(LegacyOwner form, List<FormDefinition> drafts, CancellationToken ct)
    {
        var stray = drafts.FirstOrDefault(row => row.Id != form.ActiveDefinitionId);
        if (stray is null || (stray.ModifiedAt ?? stray.CreatedAt) <= form.ActiveEditedAt)
        {
            return;
        }
        var head = await db.FormDrafts.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .SingleOrDefaultAsync(row => row.FormId == form.Id, ct);
        if (head is null)
        {
            head = FormDraft.ForLegacyUpgrade(form.TenantId, form.Id, form.ActiveJson);
            db.FormDrafts.Add(head);
        }
        db.FormDraftOperations.AddRange(head.Adopt(stray));
    }

    private async Task CleanAsync(LegacyOwner form, List<FormDefinition> drafts, CancellationToken ct)
    {
        // Even a deleted submission can still refer to a definition.
        var bound = await db.Submissions.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant, EndatixQueryFilterNames.SoftDelete])
            .Where(row => row.FormId == form.Id)
            .Select(row => row.FormDefinitionId).Distinct().ToHashSetAsync(ct);
        foreach (var row in drafts)
        {
            if (row.Id == form.ActiveDefinitionId)
            {
                await PromoteActiveAsync(form, row, ct);
            }
            else if (bound.Contains(row.Id))
            {
                row.UpdateDraftStatus(false);
            }
            // Keep unbound strays addressable for a by-ID writer that read them before these locks.
        }
    }

    private async Task PromoteActiveAsync(LegacyOwner form, FormDefinition row, CancellationToken ct)
    {
        // The finisher may target NumberFormDefinitions itself. A tracked Form update would include
        // concurrency columns from later migrations. The parent and definitions are already locked.
        row.UpdateDraftStatus(false);
        var revision = form.Revision + 1;
        var updated = await db.Forms.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .Where(f => f.TenantId == form.TenantId && f.Id == form.Id && f.Revision == form.Revision)
            .ExecuteUpdateAsync(set => set.SetProperty(f => f.Revision, revision)
                .SetProperty(f => f.ModifiedAt, DateTime.UtcNow), ct);
        if (updated != 1)
        {
            throw new DbUpdateConcurrencyException("The form changed during its legacy draft upgrade.");
        }
        var promoted = new LegacyDefinitionPromoted(row, revision);
        db.OutboxMessages.Add(OutboxIntegrationEventDispatcher.CreateMessage(promoted, form.TenantId));
        var logger = db.GetService<ILoggerFactory>().CreateLogger(nameof(LegacyDraftUpgrade));
        LogActive(logger, form.Id, row.Id);
    }

    // Keep the historical, unversioned event shape without hydrating a current Form on the old schema.
    private sealed class LegacyDefinitionPromoted(FormDefinition definition, long revision) : DomainEventBase, IIntegrationEvent
    {
        public string EventType => FormDefinitionUpdatedEvent.EventTypeName;
        public object GetPayload() => new { formId = definition.FormId, tenantId = definition.TenantId, formDefinitionId = definition.Id, revision };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Promoted active legacy draft {DefinitionId} for form {FormId}; requested schema compilation.")]
    private static partial void LogActive(ILogger logger, long formId, long definitionId);
}
