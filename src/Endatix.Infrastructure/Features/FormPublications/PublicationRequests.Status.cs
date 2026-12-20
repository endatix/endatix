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
        var row = await Rows(request.FormId).AsNoTracking().Where(p => p.Id == request.Id).SingleOrDefaultAsync(ct);
        return row is null ? Result.NotFound("Publication not found.") : row.View();
    }
}
