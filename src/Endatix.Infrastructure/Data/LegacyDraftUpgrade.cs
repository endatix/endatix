using Endatix.Core.Entities;
using Endatix.Core.Events;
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
        var finish = await FinisherAsync(db, ct);
        if (finish is null)
        {
            return;
        }
        // EF can invoke seeding after committing the last migration. In that case we
        // must own the transaction that covers row locks, adoption and dequeue.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        await DrainAsync(db, finish, ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
    }

    private static async Task<Func<long, CancellationToken, Task>?> FinisherAsync(AppDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            return null;
        }
        var applied = await db.Database.GetAppliedMigrationsAsync(ct);
        if (!applied.Any(id => id.EndsWith("_NumberFormDefinitions", StringComparison.Ordinal)))
        {
            return null;
        }
        var seeder = new LegacyDraftUpgradeSeeder(db);
        return applied.Any(id => id.EndsWith("_FinalizeDefinitionNumbers", StringComparison.Ordinal))
            ? seeder.NotifyPromotionAsync : seeder.UpgradeFormAsync;
    }

    private static async Task DrainAsync(AppDbContext db, Func<long, CancellationToken, Task> finish, CancellationToken ct)
    {
        var pending = db.Set<LegacyDraftUpgrade>();
        while (await pending.OrderBy(row => row.FormId).Select(row => (long?)row.FormId).FirstOrDefaultAsync(ct) is long id)
        {
            await finish(id, ct);
            await pending.Where(row => row.FormId == id).ExecuteDeleteAsync(ct);
        }
    }

    private async Task NotifyPromotionAsync(long id, CancellationToken ct)
    {
        await LockLegacyRowsAsync(id, ct);
        var form = await db.Forms.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant]).Include(f => f.ActiveDefinition)
            .SingleOrDefaultAsync(f => f.Id == id, ct);
        if (form?.ActiveDefinition is not { } active ||
            !await db.Set<LegacyDraftUpgrade>().AnyAsync(row => row.FormId == id && row.DefinitionId == active.Id, ct))
        {
            return;
        }
        RecordPromotion(form, active);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    private void RecordPromotion(Form form, FormDefinition active)
    {
        form.IncrementRevision();
        var changed = new FormDefinitionUpdatedEvent(form, active);
        db.OutboxMessages.Add(OutboxIntegrationEventDispatcher.Message(changed, form.TenantId, changed.DateOccurred));
        var logger = db.GetService<ILoggerFactory>().CreateLogger(nameof(LegacyDraftUpgrade));
        if (logger.IsEnabled(LogLevel.Information))
        {
            LogActive(logger, form.Id, active.Id);
        }
    }

    private async Task UpgradeFormAsync(long id, CancellationToken ct)
    {
        await LockLegacyRowsAsync(id, ct);
        var form = await db.Forms.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .Include(row => row.ActiveDefinition).SingleOrDefaultAsync(row => row.Id == id, ct);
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

    // The drain holds its transaction through seeding. Lock the actual parent and
    // definition rows: a previous binary changes them without taking any application lock.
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

    private async Task AdoptAsync(Form form, List<FormDefinition> drafts, CancellationToken ct)
    {
        var active = form.ActiveDefinition;
        var stray = drafts.FirstOrDefault(row => row.Id != form.ActiveDefinitionId);
        if (stray is null || (active is not null && (stray.ModifiedAt ?? stray.CreatedAt) <= (active.ModifiedAt ?? active.CreatedAt)))
        {
            return;
        }
        var head = await db.FormDrafts.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .SingleOrDefaultAsync(row => row.FormId == form.Id, ct);
        if (head is null)
        {
            head = FormDraft.ForLegacyUpgrade(form);
            db.FormDrafts.Add(head);
        }
        db.FormDraftOperations.AddRange(head.Adopt(stray));
    }

    private async Task CleanAsync(Form form, List<FormDefinition> drafts, CancellationToken ct)
    {
        // Even a deleted submission can still refer to a definition.
        var bound = await db.Submissions.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant, EndatixQueryFilterNames.SoftDelete])
            .Where(row => row.FormId == form.Id)
            .Select(row => row.FormDefinitionId).Distinct().ToHashSetAsync(ct);
        var promoted = drafts.Where(row => row.Id == form.ActiveDefinitionId || bound.Contains(row.Id))
            .Select(row => row.Id).ToArray();
        await PromoteRowsAsync(form, promoted, ct);
        if (form.ActiveDefinition is { } active && promoted.Contains(active.Id))
        {
            RecordPromotion(form, active);
        }
    }

    private async Task PromoteRowsAsync(Form form, long[] promoted, CancellationToken ct)
    {
        if (promoted.Length == 0)
        {
            return;
        }
        // Intermediate-schema upgrade only. Queued rows and the pointer are locked. This
        // changes the legacy marker, never the content; unbound strays remain addressable.
        await db.FormDefinitions.IgnoreQueryFilters([EndatixQueryFilterNames.Tenant])
            .Where(d => d.TenantId == form.TenantId && d.FormId == form.Id && d.IsDraft && promoted.Contains(d.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.IsDraft, false).SetProperty(d => d.ModifiedAt, DateTime.UtcNow), ct);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Promoted active legacy draft {DefinitionId} for form {FormId}; requested schema compilation.")]
    private static partial void LogActive(ILogger logger, long formId, long definitionId);
}
