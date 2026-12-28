using System.Data;
using Ardalis.Specification.EntityFrameworkCore;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Features.FormPublications;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed partial class FormDraftRepository(AppDbContext db, IUniqueConstraintViolationChecker unique, PublicationHold publications) : IFormDraftRepository
{
    // A concurrent first write inserts the same head; a concurrent append inserts the same history version.
    private static readonly string[] _raceConstraints = ["PK_FormDrafts", "AK_FormDrafts_Tenant", "PK_FormDraftOperations"];

    public Task<Result<DraftComparison>> ReadComparisonAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        ReadConsistentAsync((tenantId, formId), ReadStateAsync, cancellationToken);

    public Task<Result<DraftResponse>> ReadAsync(long tenantId, long formId, CancellationToken ct) =>
        ReadConsistentAsync((tenantId, formId), ReadResponseAsync, ct);

    public async Task<Result<DraftTarget>> FindTargetAsync(long tenantId, long formId, CancellationToken cancellationToken)
    {
        var target = tenantId > 0
            ? await db.Forms.AsNoTracking().Where(form => form.TenantId == tenantId && form.Id == formId)
                .Select(form => new DraftTarget(form.Id, form.TenantId, form.ActiveDefinitionId)).SingleOrDefaultAsync(cancellationToken)
            : null;
        if (target is null)
        {
            return Result.NotFound("Form not found.");
        }
        return target;
    }

    public Task<FormDraft?> FindHeadAsync(DraftTarget target, CancellationToken cancellationToken) =>
        db.FormDrafts.SingleOrDefaultAsync(head => head.FormId == target.FormId && head.TenantId == target.TenantId, cancellationToken);

    public async Task<string> ImportLiveAsync(DraftTarget target, CancellationToken cancellationToken)
    {
        if (target.ActiveDefinitionId is not { } id)
        {
            return FormDefinitionDefaults.Json;
        }
        // PublishedJson is text and JsonData is jsonb on PostgreSQL, so the two are joined here, not in SQL.
        var live = await db.FormDefinitions.AsNoTracking()
            .Where(d => d.Id == id && d.FormId == target.FormId && d.TenantId == target.TenantId)
            .Select(d => new { Published = EF.Property<string?>(d, "PublishedJson"), d.JsonData }).SingleOrDefaultAsync(cancellationToken);
        return live?.Published ?? live?.JsonData ?? FormDefinitionDefaults.Json;
    }

    public async Task<int?> ActiveNumberAsync(DraftTarget target, CancellationToken cancellationToken)
    {
        if (target.ActiveDefinitionId is not { } id)
        {
            return null;
        }
        // The highest number first: a publication that commits between the two reads has then stored the live version's own.
        var highest = await LiveVersionNumber.HighestAsync(db, target.FormId, cancellationToken);
        var neverPublished = db.FormDefinitions.WithSpecification(new NeverPublishedSpec());
        var live = await db.FormDefinitions.AsNoTracking()
            .Where(d => d.Id == id && d.FormId == target.FormId && d.TenantId == target.TenantId)
            .Select(d => new { d.Number, IsNeverPublished = neverPublished.Any(version => version.Id == d.Id) })
            .SingleOrDefaultAsync(cancellationToken);
        return live is null || live.IsNeverPublished ? null : checked((int)(live.Number ?? LiveVersionNumber.Next(highest)));
    }

    public async Task<DraftHistory> ReadHistoryAsync(FormDraft head, CancellationToken cancellationToken)
    {
        if (head.Version == 0)
        {
            return DraftHistory.None;
        }
        var lastActor = await db.FormDraftOperations.AsNoTracking()
            .Where(row => row.FormId == head.FormId && row.TenantId == head.TenantId && row.Version == head.Version)
            .Select(row => row.Actor)
            .SingleOrDefaultAsync(cancellationToken);
        var snapshot = await LatestSnapshotVersionAsync((head.TenantId, head.FormId), head.Version, cancellationToken);
        return new DraftHistory(lastActor, checked((int)(head.Version - snapshot)));
    }

    public async Task<long> LatestSnapshotVersionAsync((long Tenant, long Form) key, long throughVersion, CancellationToken cancellationToken) =>
        await db.FormDraftOperations.Where(row => row.TenantId == key.Tenant && row.FormId == key.Form && row.Version <= throughVersion && row.Kind == FormDraftOperationKinds.SNAPSHOT)
            .MaxAsync(row => (long?)row.Version, cancellationToken) ?? 0;

    public async Task<bool> SaveUnlessMovedAsync(FormDraft head, IReadOnlyList<FormDraftOperation> rows, CancellationToken cancellationToken)
    {
        Track(head, rows);
        try
        {
            if (await db.SaveUnlessMovedAsync(cancellationToken))
            {
                return true;
            }
        }
        catch (DbUpdateException race) when (_raceConstraints.Any(name => unique.IsViolationOf(race, name)))
        {
            // Another writer inserted the same head or version first.
        }
        Detach(head, rows);
        return false;
    }

    private void Track(FormDraft head, IReadOnlyList<FormDraftOperation> rows)
    {
        if (db.Entry(head).State == EntityState.Detached)
        {
            db.FormDrafts.Add(head);
        }
        db.FormDraftOperations.AddRange(rows);
    }

    private void Detach(FormDraft head, IReadOnlyList<FormDraftOperation> rows)
    {
        foreach (var row in rows)
        {
            db.Entry(row).State = EntityState.Detached;
        }
        db.Entry(head).State = EntityState.Detached;
    }

    private async Task<Result<Form>> FindReadableFormAsync(long tenantId, long formId, CancellationToken cancellationToken)
    {
        var form = tenantId > 0
            ? await db.Forms.AsNoTracking().Include(form => form.ActiveDefinition)
                .SingleOrDefaultAsync(form => form.TenantId == tenantId && form.Id == formId, cancellationToken)
            : null;
        if (form is null)
        {
            return Result.NotFound("Form not found.");
        }
        return form;
    }

    private async Task<DraftResponse> ReadResponseAsync(Form form, CancellationToken ct)
    {
        var (head, live) = await ReadStateAsync(form, ct);
        return DraftResponse.From(head, live, await ReadHistoryAsync(head, ct));
    }

    private async Task<DraftComparison> ReadStateAsync(Form form, CancellationToken ct)
    {
        var head = await db.FormDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.FormId == form.Id && d.TenantId == form.TenantId, ct)
            ?? FormDraft.ProjectLive(form);
        var live = LiveVersionNumber.LiveOf(form);
        var number = await LiveVersionNumber.ShownAsync(db, live, ct);
        return new DraftComparison(head, new DraftLive(form.ActiveDefinitionId, checked((int?)number), FormDraft.LiveJson(form)));
    }

    private Task<Result<T>> ReadConsistentAsync<T>((long Tenant, long Form) key, Func<Form, CancellationToken, Task<T>> project, CancellationToken cancellationToken) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            // Protect the missing-head and stored-number ranges as well as the rows we found.
            // SQL Server need not have database snapshot isolation enabled.
            var isolation = db.Database.IsNpgsql() ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable;
            await using var transaction = await db.Database.BeginTransactionAsync(isolation, ct);
            async Task<Result<T>> ReadAsync()
            {
                var form = await FindReadableFormAsync(key.Tenant, key.Form, ct);
                return form.IsSuccess ? await project(form.Value, ct) : form.ToErrorResult<T>();
            }
            var comparison = db.Database.IsSqlServer() && key.Tenant > 0
                ? await ReadReservedAsync(key, ReadAsync, ct) : await ReadAsync();
            if (comparison.IsSuccess)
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
        return Result.Unavailable(DraftErrors.BUSY);
    }

    /// <summary>Runs a discard in the current transaction, unless a publication of the form can still go live.</summary>
    internal async Task<Result<T>> WriteUnlessPublishingAsync<T>((long Tenant, long Form) key, Func<Task<Result<T>>> discard, CancellationToken ct) =>
        await publications.RefusalAsync<T>(key, ct) ?? await WriteProjectedAsync(key, discard, ct);

    /// <summary>Holds the live pointer and document until the conditional first write is committed.</summary>
    internal async Task<Result<T>> WriteProjectedAsync<T>((long Tenant, long Form) key, Func<Task<Result<T>>> write, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await ProjectedDraftLock.TryAcquireAsync(db, key, ct))
        {
            return Result.Unavailable(DraftErrors.BUSY);
        }
        var result = await write();
        if (tx is not null && result.IsSuccess)
        {
            await tx.CommitAsync(ct);
        }
        return result;
    }
}
