using System.Data;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions.GetByNumber;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed partial class FormDraftRepository(AppDbContext db, IUniqueConstraintViolationChecker unique)
    : IFormDraftRepository, IQueryHandler<GetFormDefinitionByNumber, Result<FormDefinition>>
{
    public async Task<Result<Form>> FindReadableFormAsync(long tenantId, long formId, CancellationToken cancellationToken)
    {
        var forms = db.Forms.AsNoTracking().Where(f => tenantId > 0 && f.TenantId == tenantId && f.Id == formId);
        var form = await forms.Select(Form.DraftOwnerProjection).SingleOrDefaultAsync(cancellationToken);
        if (form is null)
        {
            return Result.NotFound("Form not found.");
        }
        if (await IsUpgradePendingAsync(formId, cancellationToken))
        {
            return Result.Unavailable("This form's draft upgrade is pending. Retry after the upgrade finishes.");
        }
        if (await HasPublicationClaimsAsync(cancellationToken) && await DefinitionNumberClaims.NeedsReconciliationAsync(db, form, cancellationToken))
        {
            return Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED);
        }
        return form;
    }

    // NumberFormDefinitions can be the installed schema during a rolling upgrade.
    private Task<bool> HasPublicationClaimsAsync(CancellationToken ct)
    {
        var query = db.Database.IsSqlServer()
            ? "SELECT CAST(CASE WHEN OBJECT_ID(N'FormPublications', N'U') IS NULL THEN 0 ELSE 1 END AS bit) AS Value"
            : """SELECT to_regclass('"FormPublications"') IS NOT NULL AS "Value" """;
        return db.Database.SqlQueryRaw<bool>(query).SingleAsync(ct);
    }

    public Task<Result<DraftComparison>> ReadComparisonAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        ReadConsistentAsync((tenantId, formId), ReadDocumentsAsync, cancellationToken);

    public Task<Result<DraftResponse>> ReadAsync(long tenantId, long formId, CancellationToken ct) =>
        ReadConsistentAsync((tenantId, formId), ReadResponseAsync, ct);

    public async Task<Result<FormDefinition>> Handle(GetFormDefinitionByNumber request, CancellationToken cancellationToken)
    {
        var key = (db.GetTenantId(), request.FormId);
        var read = await ReadConsistentAsync(key, (form, ct) => db.FormDefinitions.AsNoTracking().SingleOrDefaultAsync(
            d => d.TenantId == form.TenantId && d.FormId == form.Id && d.Number == request.Number, ct), cancellationToken);
        if (!read.IsSuccess)
        {
            return read.ToErrorResult<FormDefinition>();
        }
        return read.Value is { } found ? Result.Success(found) : Result.NotFound("Form definition not found.");
    }

    private async Task<DraftResponse> ReadResponseAsync(Form form, CancellationToken ct)
    {
        var head = await db.FormDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.FormId == form.Id && d.TenantId == form.TenantId, ct)
            ?? FormDraft.ForLegacyUpgrade(form);
        var lastActor = await LastActorAsync(form.Id, head.Version, ct);
        var sinceSnapshot = checked((int)(head.Version - await LatestSnapshotVersionAsync(form.Id, head.Version, ct)));
        return DraftResponse.From(head, (form, await ActiveNumberAsync(form, ct)), (lastActor, sinceSnapshot));
    }

    private Task<Result<T>> ReadConsistentAsync<T>((long Tenant, long Form) key, Func<Form, CancellationToken, Task<T>> project, CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            // Protect the missing-head, pending-queue and legacy ordinal ranges as well as the
            // rows we found. SQL Server need not have database snapshot isolation enabled.
            var isolation = db.Database.IsNpgsql() ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable;
            await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(isolation, ct) : null;
            async Task<Result<T>> ReadAsync()
            {
                var form = await FindReadableFormAsync(key.Tenant, key.Form, ct);
                return form.IsSuccess ? await project(form.Value, ct) : form.ToErrorResult<T>();
            }
            var comparison = db.Database.IsSqlServer() && key.Tenant > 0
                ? await ReadReservedAsync(key, ReadAsync, ct) : await ReadAsync();
            if (transaction is not null && comparison.IsSuccess)
            {
                await transaction.CommitAsync(ct);
            }
            return comparison;
        }, cancellationToken);

    // SqlClient can surface a cancelled non-query reservation as a native
    // attention error. Preserve cancellation separately from lock contention.
    private async Task<Result<T>> ReadReservedAsync<T>((long Tenant, long Form) key, Func<Task<Result<T>>> read, CancellationToken ct)
    {
        try
        {
            if (await ProjectedDraftLock.TryReserveSqlServerReadAsync(db, key, ct))
            {
                return await SqlServerReadLockTimeout.WithoutWaitingAsync(db, read, ct);
            }
        }
        catch (Exception error) when (ct.IsCancellationRequested && error.GetBaseException() is Microsoft.Data.SqlClient.SqlException)
        {
            throw new OperationCanceledException("The coherent form read was cancelled.", error, ct);
        }
        catch (Exception error) when (ProjectedDraftLock.IsRowContention(error.GetBaseException()))
        {
            // The read owns no writes. Release its locks before the caller retries.
        }
        ct.ThrowIfCancellationRequested();
        return Result.Unavailable(ProjectedDraftLock.BUSY);
    }

    private async Task<DraftComparison> ReadDocumentsAsync(Form form, CancellationToken ct)
    {
        var head = await db.FormDrafts.Where(row => row.TenantId == form.TenantId && row.FormId == form.Id)
            .Select(row => new { row.Version, row.JsonData, row.ContentHash }).SingleOrDefaultAsync(ct);
        var number = await ActiveNumberAsync(form, ct);
        var published = form.ActiveDefinition?.JsonData;
        return new DraftComparison(head?.Version ?? 0, number, published, head?.JsonData)
        {
            LiveTargetToken = number.HasValue ? FormDraft.LiveTargetFor(form) : null,
            DraftHash = head?.ContentHash,
            BaselineToken = head is null ? FormDraft.ForLegacyUpgrade(form).BaselineFor(form.ActiveDefinitionId) : null
        };
    }

    public async Task<Result<DraftResponse>> WriteProjectedAsync((long Tenant, long Form) key, Func<Task<Result<DraftResponse>>> write, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await ProjectedDraftLock.TryAcquireAsync(db, key, ct))
        {
            return Result.Unavailable(ProjectedDraftLock.BUSY);
        }
        var result = await write();
        if (tx is not null && result.IsSuccess)
        {
            await tx.CommitAsync(ct);
        }
        return result;
    }

    public Task<Form?> FindFormAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        db.Forms.AsNoTracking().Include(form => form.ActiveDefinition)
            .SingleOrDefaultAsync(form => form.TenantId == tenantId && form.Id == formId, cancellationToken);

    public Task<FormDraft?> FindHeadAsync(long formId, CancellationToken cancellationToken) =>
        db.FormDrafts.SingleOrDefaultAsync(head => head.FormId == formId, cancellationToken);

    public Task<bool> IsUpgradePendingAsync(long formId, CancellationToken cancellationToken) =>
        db.Set<LegacyDraftUpgrade>().AnyAsync(row => row.FormId == formId, cancellationToken);

    public async Task<int?> ActiveNumberAsync(Form form, CancellationToken cancellationToken)
    {
        if (form.ActiveDefinition is not { } active || active.Number.HasValue)
        {
            return checked((int?)form.ActiveDefinition?.Number);
        }
        if (await HasPublicationClaimsAsync(cancellationToken))
        {
            return await new DefinitionOrdinals(db, form).ActiveAsync(cancellationToken);
        }
        return await LegacyOrdinalAsync(form, active, cancellationToken);
    }

    private async Task<int?> LegacyOrdinalAsync(Form form, FormDefinition active, CancellationToken cancellationToken)
    {
        var definitions = db.FormDefinitions.Where(row => row.TenantId == form.TenantId && row.FormId == form.Id);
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
