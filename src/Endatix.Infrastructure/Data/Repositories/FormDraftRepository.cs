using System.Data;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed class FormDraftRepository(AppDbContext db, IUniqueConstraintViolationChecker unique)
    : IFormDraftRepository
{
    public async Task<Result<Form>> FindReadableFormAsync(long tenantId, long formId, CancellationToken cancellationToken)
    {
        var form = tenantId > 0 ? await FindFormAsync(tenantId, formId, cancellationToken) : null;
        return await WhenReadableAsync(form, formId, cancellationToken);
    }

    private async Task<Result<T>> WhenReadableAsync<T>(T? form, long formId, CancellationToken cancellationToken) where T : class
    {
        if (form is null)
        {
            return Result.NotFound("Form not found.");
        }
        if (await IsUpgradePendingAsync(formId, cancellationToken))
        {
            return Result.Unavailable("This form's draft upgrade is pending. Retry after the upgrade finishes.");
        }
        return form;
    }

    public async Task<Result<PublishedDraftSource>> ReadPublishedSourceAsync(long tenantId, long formId, CancellationToken ct)
    {
        // Draft reads and writes are available between the numbering script and the migration finisher.
        // Later Form columns do not exist yet, even for a form with no pending adoption.
        var source = await db.Forms.Where(f => tenantId > 0 && f.TenantId == tenantId && f.Id == formId)
            .Select(f => new
            {
                Active = f.ActiveDefinition == null ? null : new ActiveDocument(f.ActiveDefinition.Id,
                    f.ActiveDefinition.CreatedAt, f.ActiveDefinition.Number, f.ActiveDefinition.JsonData)
            }).SingleOrDefaultAsync(ct);
        var readable = await WhenReadableAsync(source, formId, ct);
        if (!readable.IsSuccess)
        {
            return readable.ToErrorResult<PublishedDraftSource>();
        }
        var active = readable.Value.Active;
        return new PublishedDraftSource(active?.Json, await ActiveNumberAsync(formId, active, ct));
    }

    public Task<Result<DraftComparison>> ReadComparisonAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            // Protect the missing-head, pending-queue and legacy ordinal ranges as well as the
            // rows we found. SQL Server need not have database snapshot isolation enabled.
            var isolation = db.Database.IsNpgsql() ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable;
            await using var transaction = await db.Database.BeginTransactionAsync(isolation, ct);
            var source = await ReadPublishedSourceAsync(tenantId, formId, ct);
            var head = source.IsSuccess ? await db.FormDrafts.Where(r => r.TenantId == tenantId && r.FormId == formId)
                .Select(r => new { r.Version, r.JsonData, r.ContentHash }).SingleOrDefaultAsync(ct) : null;
            await transaction.CommitAsync(ct);
            return source.Map(published => new DraftComparison(head?.Version ?? 0, published.PublishedNumber,
                published.PublishedJson, head?.JsonData)
            { DraftHash = head?.ContentHash });
        }, cancellationToken);

    public Task<Form?> FindFormAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        db.Forms.AsNoTracking().Include(form => form.ActiveDefinition)
            .SingleOrDefaultAsync(form => form.TenantId == tenantId && form.Id == formId, cancellationToken);

    public Task<FormDraft?> FindHeadAsync(long formId, CancellationToken cancellationToken) =>
        db.FormDrafts.SingleOrDefaultAsync(head => head.FormId == formId, cancellationToken);

    public Task<bool> IsUpgradePendingAsync(long formId, CancellationToken cancellationToken) =>
        db.Set<LegacyDraftUpgrade>().AnyAsync(row => row.FormId == formId, cancellationToken);

    private sealed record ActiveDocument(long Id, DateTime CreatedAt, long? Number, string Json);

    public Task<int?> ActiveNumberAsync(Form form, CancellationToken cancellationToken) =>
        ActiveNumberAsync(form.Id, form.ActiveDefinition is { } definition
            ? new ActiveDocument(definition.Id, definition.CreatedAt, definition.Number, definition.JsonData) : null, cancellationToken);

    private async Task<int?> ActiveNumberAsync(long formId, ActiveDocument? active, CancellationToken cancellationToken)
    {
        if (active is null)
        {
            return null;
        }

        if (active.Number is long number)
        {
            return checked((int)number);
        }

        var definitions = db.FormDefinitions.Where(row => row.FormId == formId);
        var lastNumber = await definitions.MaxAsync(row => row.Number, cancellationToken) ?? 0;
        var offset = await definitions.CountAsync(row => row.Number == null && (!row.IsDraft || row.Id == active.Id || row.Submissions.Any())
            && (row.CreatedAt < active.CreatedAt || (row.CreatedAt == active.CreatedAt && row.Id <= active.Id)), cancellationToken);
        return checked((int)lastNumber + offset);
    }

    public Task<Actor?> LastActorAsync(long formId, long version, CancellationToken cancellationToken) =>
        db.FormDraftOperations.AsNoTracking()
            .Where(row => row.FormId == formId && row.Version == version)
            .Select(row => row.Actor)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<long> LatestSnapshotVersionAsync(long formId, long throughVersion, CancellationToken cancellationToken) =>
        await db.FormDraftOperations.Where(row => row.FormId == formId && row.Version <= throughVersion && row.Kind == FormDraftOperationKinds.SNAPSHOT)
            .MaxAsync(row => (long?)row.Version, cancellationToken) ?? 0;

    public async Task<bool> SaveOrConcedeAsync(FormDraft head, IReadOnlyList<FormDraftOperation> rows, CancellationToken cancellationToken)
    {
        if (db.Entry(head).State == EntityState.Detached)
        {
            db.FormDrafts.Add(head);
        }

        db.FormDraftOperations.AddRange(rows);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (IsLostRace(exception))
        {
            Detach(head, rows);
            return false;
        }
    }

    private void Detach(FormDraft head, IReadOnlyList<FormDraftOperation> rows)
    {
        foreach (var row in rows)
        {
            db.Entry(row).State = EntityState.Detached;
        }
        db.Entry(head).State = EntityState.Detached;
    }

    private bool IsLostRace(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException || unique.AnalyzeUniqueConstraint(exception).IsUniqueConstraintViolation;
}
