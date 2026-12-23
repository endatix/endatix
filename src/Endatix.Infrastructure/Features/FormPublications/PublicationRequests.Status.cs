using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed partial class PublicationRequests
{
    public Task<Result<PublicationView>> Handle(ReadPublication request, CancellationToken cancellationToken) =>
        ReadStatusAsync(ct => ReadOperationAsync(request, ct), cancellationToken);

    public Task<Result<PublicationView>> Handle(ReadRunningPublication request, CancellationToken cancellationToken) =>
        ReadStatusAsync(ct => ReadRunningAsync(request.FormId, ct), cancellationToken);

    private Task<Result<PublicationView>> ReadStatusAsync(Func<CancellationToken, Task<Result<PublicationView>>> read, CancellationToken ct) =>
        db.Database.IsSqlServer() ? WithinDeadlineAsync(read, PublicationErrors.STATUS_BUSY, ct) : read(ct);

    private async Task<Result<PublicationView>> ReadOperationAsync(ReadPublication request, CancellationToken ct)
    {
        var row = await Rows(request.FormId).AsNoTracking().Where(p => p.Id == request.Id).SingleOrDefaultAsync(ct);
        return row is null ? Result.NotFound("Publication not found.") : row.View();
    }

    private async Task<Result<PublicationView>> ReadRunningAsync(long formId, CancellationToken ct)
    {
        var row = await Running(formId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (row is not null)
        {
            return row.View();
        }
        var exists = tenant.TenantId > 0 && await db.Forms.AnyAsync(f => f.Id == formId && f.TenantId == tenant.TenantId, ct);
        return exists ? Result<PublicationView>.NoContent() : Result.NotFound("Form not found.");
    }
}
