using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftReader(IFormDraftRepository drafts, ITenantContext tenant) :
    IQueryHandler<ReadDraft, Result<DraftResponse>>, IQueryHandler<ReadDraftDiff, Result<DraftDiffResponse>>
{
    public Task<Result<DraftResponse>> Handle(ReadDraft request, CancellationToken cancellationToken) =>
        drafts.ReadAsync(tenant.TenantId, request.FormId, cancellationToken);

    public async Task<Result<DraftDiffResponse>> Handle(ReadDraftDiff request, CancellationToken cancellationToken)
    {
        var state = await drafts.ReadComparisonAsync(tenant.TenantId, request.FormId, cancellationToken);
        if (!state.IsSuccess)
        {
            return state.ToErrorResult<DraftDiffResponse>();
        }
        return Compare(state.Value) with { LiveTargetToken = state.Value.LiveTargetToken, BaselineToken = state.Value.BaselineToken };
    }

    private static DraftDiffResponse Compare(DraftComparison comparison)
    {
        var (version, number, publishedJson, draftJson) = comparison;
        if (publishedJson is null || draftJson is null)
        {
            return new DraftDiffResponse(version, number, []);
        }
        var published = CanonicalSurveyJson.WritePublished(publishedJson);
        var draft = CanonicalSurveyJson.WritePublished(draftJson);
        var changes = SurveyDiff.Compare(published, draft);
        return changes.Count == 0 ? new DraftDiffResponse(version, number, changes)
            : new DraftDiffResponse(version, number, changes, published, draft);
    }
}
