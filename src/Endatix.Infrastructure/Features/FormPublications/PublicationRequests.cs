using System.Globalization;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

/// <summary>Admits publications and check runs under the form's publication lock, and reads their status.</summary>
internal sealed partial class PublicationRequests(AppDbContext db, ITenantContext tenant, IActorAccessor actor, PublicationLock formLock,
    ILogger<PublicationRequests> logger) :
    ICommandHandler<StartPublication, Result<PublicationView>>, IQueryHandler<ReadPublication, Result<PublicationView>>,
    IQueryHandler<ReadRunningPublication, Result<PublicationView>>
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
            return Result.Unavailable(PublicationErrors.BUSY);
        }
    }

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
        return admitted is not null ? result : Result.Unavailable(PublicationErrors.UNCONFIRMED);
    }

    private async Task<(Result<PublicationView>, bool)> FreezeAttemptAsync(StartPublication request, Actor requestedBy, CancellationToken ct)
    {
        var result = request.Options.Mode == FormPublication.CHECK && db.Database.IsSqlServer()
            ? await WithinDeadlineAsync(token => FreezeAsync(request, requestedBy, token), PublicationErrors.CHECK_TIMED_OUT, ct)
            : await FreezeAsync(request, requestedBy, ct);
        // A coalesced check is read without tracking and admitted no operation: nothing to commit.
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
            // A native lock timeout can come back as a normal busy result. Observe cancellation on that path too,
            // before admission can commit.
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
        return ProjectedDraftLock.IsRowContention(error.GetBaseException()) ? DraftErrors.BUSY : null;
    }

    private async Task<Result<PublicationView>> FreezeAsync(StartPublication request, Actor requestedBy, CancellationToken ct)
    {
        var busy = request.Options.Mode == FormPublication.PUBLISH ? await BusyAsync(request.FormId, ct) : null;
        if (busy is not null)
        {
            return busy;
        }
        if (request.Version == 0 && !await ProjectedDraftLock.TryAcquireAsync(db, (tenant.TenantId, request.FormId), ct))
        {
            return Result.Unavailable(DraftErrors.BUSY);
        }
        var form = await db.Forms.AsNoTracking().Include(f => f.ActiveDefinition)
            .SingleOrDefaultAsync(f => f.TenantId == tenant.TenantId && f.Id == request.FormId, ct);
        return form is null ? Result.NotFound("Form not found.") : await AdmitAsync(request, (form, requestedBy), ct);
    }

    private async Task<Result<PublicationView>?> BusyAsync(long formId, CancellationToken ct)
    {
        try
        {
            var open = db.Database.IsSqlServer() ? await OpenPublicationSqlServerAsync(formId, ct) : await OpenPublicationAsync(formId, ct);
            return open is { } id ? InProgress(id) : null;
        }
        catch (Exception ex) when (ProjectedDraftLock.IsRowContention(ex))
        {
            return Result.Unavailable(DraftErrors.BUSY);
        }
    }

    private static Result<PublicationView> InProgress(long id) => Result<PublicationView>.Conflict(
        new ExistingResource(PublicationErrorCodes.IN_PROGRESS, "publicationId", id.ToString(CultureInfo.InvariantCulture)),
        "This form already has a publication in progress.");

    private Task<long?> OpenPublicationAsync(long formId, CancellationToken ct) =>
        Running(Rows(formId)).Select(p => (long?)p.Id).SingleOrDefaultAsync(ct);

    // At most one: IX_FormPublications_Unfinished is unique.
    private static IQueryable<FormPublication> Running(IQueryable<FormPublication> ofForm) =>
        ofForm.Where(p => p.Mode == FormPublication.PUBLISH && p.CompletedAt == null);

    // With RCSI off even a read of the live parent waits for its writer. The native row timeout is set inside
    // sp_executesql (and the parameterized query is itself an sp_executesql call), so SQL Server restores the
    // connection's setting when it returns: a pooled connection keeps no 3 s timeout.
    internal const string OPEN_PUBLICATION_SQL_SERVER = """
        EXEC sp_executesql N'SET LOCK_TIMEOUT 3000;
        SELECT p.Id AS Value FROM FormPublications p JOIN Forms f ON f.Id=p.FormId AND f.TenantId=p.TenantId
        WHERE p.FormId=@form AND p.TenantId=@tenant AND p.Mode=''publish'' AND p.CompletedAt IS NULL AND p.IsDeleted=0 AND f.IsDeleted=0;',
        N'@form bigint, @tenant bigint', @form={0}, @tenant={1};
        """;

    private async Task<long?> OpenPublicationSqlServerAsync(long formId, CancellationToken ct)
    {
        var rows = await db.Database.SqlQueryRaw<long>(OPEN_PUBLICATION_SQL_SERVER, formId, tenant.TenantId).ToListAsync(ct);
        return rows.Count == 0 ? null : rows.Single();
    }

    private async Task<Result<PublicationView>> AdmitAsync(StartPublication request, (Form Form, Actor Actor) source, CancellationToken ct)
    {
        var draft = await db.FormDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.TenantId == tenant.TenantId && d.FormId == request.FormId, ct)
            ?? FormDraft.ProjectLive(source.Form);
        if (!draft.Accepts(request.Version, request.BaselineToken, source.Form.ActiveDefinitionId))
        {
            return Result.Conflict("This form changed elsewhere.");
        }
        var options = request.Options with { BaselineToken = request.BaselineToken };
        return options.Mode == FormPublication.PUBLISH
            ? await CreateAsync(draft, (options, source.Actor), ct)
            : await CheckAsync(draft, (options, request.Refresh, source.Actor), ct);
    }

    // Repeated checks of one observation reuse its run until the caller asks for a fresh one after it ended.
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

    // Only a start reads through this; a status read uses StoredRows. On SQL Server the statement starts at the form,
    // the row the live commit locks first.
    private IQueryable<FormPublication> Rows(long formId)
    {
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
