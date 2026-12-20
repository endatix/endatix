using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftReader(IFormDraftRepository drafts, ITenantContext tenant) :
    IQueryHandler<ReadDraft, Result<DraftResponse>>, IQueryHandler<ReadDraftDiff, Result<DraftDiffResponse>>
{
    public Task<Result<DraftResponse>> Handle(ReadDraft request, CancellationToken cancellationToken) =>
        drafts.ReadAsync(tenant.TenantId, request.FormId, cancellationToken);

    public async Task<Result<DraftDiffResponse>> Handle(ReadDraftDiff request, CancellationToken cancellationToken)
    {
        var comparison = await drafts.ReadComparisonAsync(tenant.TenantId, request.FormId, cancellationToken);
        return comparison.IsSuccess ? DraftDiffResponse.From(comparison.Value) : comparison.ToErrorResult<DraftDiffResponse>();
    }
}
