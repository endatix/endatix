using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed partial class PublicationRequests
{
    public Task<Result<PublicationView>> Handle(ReadPublication request, CancellationToken cancellationToken) =>
        db.Database.IsSqlServer()
            ? WithinDeadlineAsync(ct => ReadOperationAsync(request, ct), PublicationErrors.STATUS_BUSY, cancellationToken)
            : ReadOperationAsync(request, cancellationToken);

    private async Task<Result<PublicationView>> ReadOperationAsync(ReadPublication request, CancellationToken ct)
    {
        var row = await StatusRows(request.FormId).AsNoTracking().Where(p => p.Id == request.Id).SingleOrDefaultAsync(ct);
        return row is null ? Result.NotFound("Publication not found.") : row.View();
    }

    private IQueryable<FormPublication> StatusRows(long formId) =>
        // The commit locks the form row first. Keep the locking poll in the same order.
        db.Database.IsSqlServer() ? db.FormPublications.FromSqlInterpolated($"""
            SELECT p.* FROM Forms f WITH (FORCESEEK, INDEX(PK_Forms))
            INNER LOOP JOIN FormPublications p ON p.FormId=f.Id AND p.TenantId=f.TenantId
            WHERE f.Id={formId} AND f.TenantId={tenant.TenantId} AND f.TenantId>0 AND f.IsDeleted=0
            """) : Rows(formId);
}
