using System.Globalization;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Repositories;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationRequests(AppDbContext db, ITenantContext tenant, IActorAccessor actor,
    IFormDraftRepository drafts, PublicationLock formLock, ISender sender) :
    ICommandHandler<StartPublication, Result<PublicationView>>, IQueryHandler<ReadPublication, Result<PublicationView>>
{
    public async Task<Result<PublicationView>> Handle(StartPublication request, CancellationToken cancellationToken)
    {
        if (tenant.TenantId <= 0)
        {
            return Result.NotFound("Form not found.");
        }
        try
        {
            return await FreezeUnderLockAsync(request, cancellationToken);
        }
        catch (TransactionLockTimeoutException)
        {
            return Result.Unavailable("Publication is busy. Try again.");
        }
    }

    public Task<Result<PublicationView>> Handle(ReadPublication request, CancellationToken cancellationToken) =>
        db.Database.IsSqlServer()
            ? WithinDeadlineAsync(ct => ReadOperationAsync(request, ct), "Publication status is busy. Retry shortly.", cancellationToken)
            : ReadOperationAsync(request, cancellationToken);

    private async Task<Result<PublicationView>> ReadOperationAsync(ReadPublication request, CancellationToken cancellationToken)
    {
        // Hidden definitions can still own historical receipts. Read physical keys
        // only; keep the tenant/visibility filters on the outer operation.
        var owners = db.Database.SqlQuery<DefinitionOwner>($"""SELECT "Id", "FormId", "TenantId" FROM "FormDefinitions" """);
        var row = await Rows(request.FormId).AsNoTracking().Where(p => p.Id == request.Id)
            .Select(p => new
            {
                Operation = p,
                Owned = (p.DefinitionId == null && p.DefinitionNumber == null) ||
                    owners.Any(d => d.Id == p.DefinitionId && d.FormId == p.FormId && d.TenantId == p.TenantId)
            }).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return Result.NotFound("Publication not found.");
        }
        return row.Owned ? row.Operation.View() : Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED);
    }

    private sealed record DefinitionOwner(long Id, long FormId, long TenantId);

    private async Task<Result<PublicationView>> FreezeUnderLockAsync(StartPublication request, CancellationToken ct)
    {
        var requester = new PublicationRequester(tenant.TenantId, request.FormId, actor.Current);
        var (result, unconfirmed) = await formLock.ExecuteAsync<PublicationRequests, Result<PublicationView>>(
            (requester.TenantId, requester.FormId), (writer, token) => writer.FreezeAttemptAsync(request, requester.Actor, token), ct);
        if (!unconfirmed)
        {
            return result;
        }
        var admitted = await formLock.ObserveStatusAsync(new(requester.TenantId, requester.FormId, result.Value.Id), ct);
        return admitted is not null ? result : Result.Unavailable("Publication admission could not be confirmed. Reload before retrying.");
    }

    private async Task<(Result<PublicationView>, bool)> FreezeAttemptAsync(StartPublication request, Actor requestedBy, CancellationToken ct)
    {
        var result = request.Options.Mode == "check" && db.Database.IsSqlServer()
            ? await WithinDeadlineAsync(token => FreezeAsync(request, requestedBy, token), "Check admission timed out. Retry shortly.", ct)
            : await FreezeAsync(request, requestedBy, ct);
        // A coalesced check is read without tracking and did not admit an operation.
        return (result, result.IsSuccess && db.FormPublications.Local.Count != 0);
    }

    // Bound the whole database observation, including any waits after admission.
    private static async Task<Result<PublicationView>> WithinDeadlineAsync(Func<CancellationToken, Task<Result<PublicationView>>> run,
        string timeoutMessage, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var result = await run(deadline.Token);
            // A native lock timeout can be returned as a normal busy result.
            // Observe cancellation on that path too, before admission can commit.
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (UnavailableMessage(error, timeoutMessage, deadline.Token) is { } message)
        {
            ct.ThrowIfCancellationRequested();
            return Result.Unavailable(message);
        }
    }

    private static string? UnavailableMessage(Exception error, string timeoutMessage, CancellationToken deadline)
    {
        if (deadline.IsCancellationRequested &&
            (error is OperationCanceledException || error.GetBaseException() is Microsoft.Data.SqlClient.SqlException))
        {
            return timeoutMessage;
        }
        return ProjectedDraftLock.IsRowContention(error.GetBaseException()) ? ProjectedDraftLock.BUSY : null;
    }

    private async Task<Result<PublicationView>> FreezeAsync(StartPublication request, Actor requestedBy, CancellationToken ct)
    {
        var busy = request.Options.Mode == "publish" ? await BusyAsync(request.FormId, ct) : null;
        if (busy is not null)
        {
            return busy;
        }
        if (request.Version == 0 && !await ProjectedDraftLock.TryAcquireAsync(db, (tenant.TenantId, request.FormId), ct))
        {
            return Result.Unavailable(ProjectedDraftLock.BUSY);
        }
        var form = await drafts.FindReadableFormAsync(tenant.TenantId, request.FormId, ct);
        if (!form.IsSuccess)
        {
            return form.ToErrorResult<PublicationView>();
        }
        return await AdmitAsync(request, (form.Value, requestedBy), ct);
    }

    private async Task<Result<PublicationView>?> BusyAsync(long formId, CancellationToken ct)
    {
        try
        {
            var open = db.Database.IsSqlServer() ? await BusySqlServerAsync(formId, ct) : await OpenPublicationAsync(formId, ct);
            return open?.Refusal();
        }
        catch (Exception ex) when (ProjectedDraftLock.IsRowContention(ex))
        {
            return Result.Unavailable(ProjectedDraftLock.BUSY);
        }
    }

    private sealed record OpenPublication(long Id, bool WrongTenant)
    {
        internal Result<PublicationView> Refusal()
        {
            var existing = new ExistingResource("publication_in_progress", "publicationId", Id.ToString(CultureInfo.InvariantCulture));
            return WrongTenant ? Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED)
                : Result<PublicationView>.Conflict(existing, "This form already has a publication in progress.");
        }
    }

    private Task<OpenPublication?> OpenPublicationAsync(long formId, CancellationToken ct)
    {
        var claims = DefinitionNumberClaims.All(db);
        return Rows(formId).Where(p => p.Mode == "publish" && p.CompletedAt == null).Select(p => new OpenPublication(p.Id,
            claims.Any(c => c.FormId == p.FormId && c.TenantId != p.TenantId))).SingleOrDefaultAsync(ct);
    }

    private async Task<OpenPublication?> BusySqlServerAsync(long formId, CancellationToken ct)
    {
        // With RCSI off even a read of the live parent waits for its writer. Scope the
        // native row timeout to this whole lookup, including both sides of the join.
        const string sql = $$"""
            EXEC sp_executesql N'SET LOCK_TIMEOUT 3000;
            SELECT p.Id, CAST(CASE WHEN EXISTS (SELECT 1 FROM ({{DefinitionNumberClaims.SQL}}) c
                WHERE c.FormId = f.Id AND c.TenantId <> f.TenantId) THEN 1 ELSE 0 END AS bit) AS WrongTenant
            FROM FormPublications p JOIN Forms f ON f.Id=p.FormId AND f.TenantId=p.TenantId
            WHERE p.FormId=@form AND p.TenantId=@tenant AND p.Mode=''publish'' AND p.CompletedAt IS NULL AND p.IsDeleted=0 AND f.IsDeleted=0;',
            N'@form bigint, @tenant bigint', @form={0}, @tenant={1};
            """;
        var rows = await db.Database.SqlQueryRaw<OpenPublication>(sql, formId, tenant.TenantId).ToListAsync(ct);
        return rows.SingleOrDefault();
    }

    private async Task<Result<PublicationView>> AdmitAsync(StartPublication request, (Form Form, Actor Actor) source, CancellationToken ct)
    {
        var draft = await db.FormDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.TenantId == tenant.TenantId && d.FormId == request.FormId, ct)
            ?? FormDraft.ForLegacyUpgrade(source.Form);
        if (draft.Version != request.Version || (request.Version == 0 && request.BaselineToken != draft.BaselineFor(source.Form.ActiveDefinitionId)))
        {
            return Result.Conflict("This form changed elsewhere.");
        }
        var options = request.Options with { BaselineToken = request.BaselineToken };
        return options.Mode == "publish" ? await CreateAsync(draft, (options, source.Actor), ct)
            : await CheckAsync(draft, (options, request.Refresh, source.Actor), ct);
    }

    private async Task<Result<PublicationView>> CheckAsync(FormDraft draft, (PublicationOptions Options, bool Refresh, Actor Actor) request, CancellationToken ct)
    {
        var last = await Rows(draft.FormId).LatestCheckAsync(new(draft.FormId, draft.Version, request.Options.BaselineToken), ct);
        if (last is not null && (!request.Refresh || last.CompletedAt is null))
        {
            return last.View();
        }
        return await CreateAsync(draft, (request.Options with { CheckAttempt = (last?.CheckAttempt ?? 0) + 1 }, request.Actor), ct);
    }

    private async Task<Result<PublicationView>> CreateAsync(FormDraft draft, (PublicationOptions Options, Actor Actor) admission, CancellationToken ct)
    {
        var publication = new FormPublication(new(tenant.TenantId, draft.FormId, admission.Actor), draft, admission.Options);
        db.Add(publication);
        await db.SaveChangesAsync(ct);
        return publication.View();
    }

    internal async Task<Result<FormPublication>> SaveLegacyDraftAsync(PublishLegacyDefinition request, Actor requestedBy, CancellationToken ct)
    {
        if (await BusyAsync(request.FormId, ct) is { } busy)
        {
            return busy.ToErrorResult<FormPublication>();
        }
        if (!await ProjectedDraftLock.TryAcquireForInlinePublicationAsync(db, (tenant.TenantId, request.FormId), ct))
        {
            return Result.Unavailable(ProjectedDraftLock.BUSY);
        }
        var form = await drafts.FindReadableFormAsync(tenant.TenantId, request.FormId, ct);
        if (!form.IsSuccess)
        {
            return form.ToErrorResult<FormPublication>();
        }
        return request.RequireActive && form.Value.ActiveDefinition is null
            ? Result.NotFound("Active form definition not found.")
            : await ReplaceAndFreezeAsync(form.Value, (request.JsonData, requestedBy), ct);
    }

    private async Task<Result<FormPublication>> ReplaceAndFreezeAsync(Form form, (string? Json, Actor Actor) replacement, CancellationToken ct)
    {
        var head = await drafts.FindHeadAsync(form.Id, ct) ?? FormDraft.ForLegacyUpgrade(form);
        var replace = new ReplaceDraft(form.Id, head.Version, replacement.Json ?? form.ActiveDefinition!.JsonData)
        { BaselineToken = head.BaselineFor(form.ActiveDefinitionId) };
        var saved = await sender.Send(replace, ct);
        if (!saved.IsSuccess)
        {
            return saved.ToErrorResult<FormPublication>();
        }
        var frozen = await drafts.FindHeadAsync(form.Id, ct) ?? head;
        return new FormPublication(new(tenant.TenantId, form.Id, replacement.Actor), frozen, new("keep_all", null, []));
    }

    private IQueryable<FormPublication> Rows(long formId)
    {
        // Commit holds the parent key before updating the operation. A locking
        // status read must not hold an operation key while waiting for that parent.
        if (db.Database.IsSqlServer())
        {
            return db.FormPublications.FromSqlInterpolated($"""
                SELECT p.* FROM Forms f WITH (FORCESEEK, INDEX(PK_Forms))
                INNER LOOP JOIN FormPublications p ON p.FormId=f.Id AND p.TenantId=f.TenantId
                WHERE f.Id={formId} AND f.TenantId={tenant.TenantId} AND f.TenantId>0 AND f.IsDeleted=0
                """);
        }
        return db.FormPublications.Where(p => p.TenantId > 0 && p.TenantId == tenant.TenantId &&
            p.FormId == formId && db.Forms.Any(f => f.Id == formId && f.TenantId == p.TenantId));
    }
}
