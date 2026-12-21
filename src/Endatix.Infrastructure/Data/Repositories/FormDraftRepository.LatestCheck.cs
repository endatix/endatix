using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed partial class FormDraftRepository : IQueryHandler<ReadLatestCheck, Result<PublicationView>>
{
    public async Task<Result<PublicationView>> Handle(ReadLatestCheck request, CancellationToken cancellationToken)
    {
        var read = await ReadConsistentAsync((db.GetTenantId(), request.FormId),
            (form, ct) => ReadMatchingCheckAsync(form, request, ct), cancellationToken);
        return read.IsSuccess ? read.Value : read.ToErrorResult<PublicationView>();
    }

    // The draft and its check are read in one consistent read, so a 412 carries the draft that made the check stale.
    private async Task<Result<PublicationView>> ReadMatchingCheckAsync(Form form, ReadLatestCheck observed, CancellationToken ct)
    {
        var head = await db.FormDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.TenantId == form.TenantId && d.FormId == form.Id, ct)
            ?? FormDraft.ProjectLive(form);
        if (!head.Accepts(observed.Version, observed.BaselineToken, form.ActiveDefinitionId))
        {
            return new StaleCheckObservation(await ReadResponseAsync(form, ct));
        }
        var rows = db.FormPublications.Where(p => p.TenantId == form.TenantId && p.FormId == form.Id);
        var check = await rows.LatestCheckAsync(observed, ct);
        return check is null ? Result.NotFound("No check exists for this draft.") : check.View();
    }
}

internal static class FormPublicationCheckQuery
{
    internal static Task<FormPublication?> LatestCheckAsync(this IQueryable<FormPublication> formPublications, ReadLatestCheck observed, CancellationToken ct) =>
        formPublications.AsNoTracking().Where(p => p.Mode == FormPublication.CHECK && p.DraftVersion == observed.Version &&
            p.BaselineToken == observed.BaselineToken).OrderByDescending(p => p.CheckAttempt).FirstOrDefaultAsync(ct);
}
