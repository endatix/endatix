using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed partial class PublicationRequests
{
    private const int STATUS_READ_ATTEMPTS = 3;

    public Task<Result<PublicationView>> Handle(ReadPublication request, CancellationToken cancellationToken) =>
        ReadStatusAsync((request.FormId, request.Id), ct => ReadOperationAsync(request, ct), cancellationToken);

    public Task<Result<PublicationView>> Handle(ReadRunningPublication request, CancellationToken cancellationToken) =>
        ReadStatusAsync((request.FormId, null), ct => ReadRunningAsync(request.FormId, ct), cancellationToken);

    // The publication's id is null when the caller asks for the form's running one.
    private Task<Result<PublicationView>> ReadStatusAsync((long FormId, long? PublicationId) asked,
        Func<CancellationToken, Task<Result<PublicationView>>> read, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? WithinDeadlineAsync(token => RetryDeadlockAsync(asked, read, token), PublicationErrors.STATUS_BUSY, ct)
            : read(ct);

    // A read changes nothing, so when SQL Server ends a deadlock by failing it, it only has to run again.
    private async Task<Result<PublicationView>> RetryDeadlockAsync((long FormId, long? PublicationId) asked,
        Func<CancellationToken, Task<Result<PublicationView>>> read, CancellationToken ct)
    {
        Exception? lost = null;
        for (var attempt = 0; attempt < STATUS_READ_ATTEMPTS; attempt++)
        {
            try
            {
                return await read(ct);
            }
            catch (Exception error) when (DatabaseDeadlocks.IsVictim(error))
            {
                ct.ThrowIfCancellationRequested();
                lost = error;
            }
        }
        logger.LogWarning(lost, "The status read of publication {PublicationId} of form {FormId} lost {Attempts} deadlocks in a row",
            asked.PublicationId, asked.FormId, STATUS_READ_ATTEMPTS);
        return Result.Unavailable(PublicationErrors.STATUS_BUSY);
    }

    // Two statements, the form first, as PublicationLock.FindVisibleAsync reads them: joined, a status read held the form
    // while it waited for the publication, and could end up in a deadlock with the writers of both.
    private async Task<Result<PublicationView>> ReadOperationAsync(ReadPublication request, CancellationToken ct)
    {
        var row = await FormExistsAsync(request.FormId, ct)
            ? await StoredRows(request.FormId).SingleOrDefaultAsync(p => p.Id == request.Id, ct)
            : null;
        return row is null ? Result.NotFound("Publication not found.") : row.View();
    }

    private async Task<Result<PublicationView>> ReadRunningAsync(long formId, CancellationToken ct)
    {
        if (!await FormExistsAsync(formId, ct))
        {
            return Result.NotFound("Form not found.");
        }
        var row = await Running(StoredRows(formId)).SingleOrDefaultAsync(ct);
        return row is null ? Result<PublicationView>.NoContent() : row.View();
    }

    private async Task<bool> FormExistsAsync(long formId, CancellationToken ct) =>
        tenant.TenantId > 0 && await db.Forms.AnyAsync(f => f.Id == formId && f.TenantId == tenant.TenantId, ct);

    private IQueryable<FormPublication> StoredRows(long formId) =>
        db.FormPublications.AsNoTracking().Where(p => p.TenantId == tenant.TenantId && p.FormId == formId);
}
