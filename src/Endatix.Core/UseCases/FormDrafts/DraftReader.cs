using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftReader(IFormDraftRepository drafts, ITenantContext tenant, IUserNameReader names) :
    IQueryHandler<ReadDraft, Result<DraftResponse>>, IQueryHandler<ReadDraftDiff, Result<DraftDiffResponse>>
{
    // The name is read after the draft's transaction ends, so it holds none of its locks.
    public async Task<Result<DraftResponse>> Handle(ReadDraft request, CancellationToken cancellationToken)
    {
        var read = await drafts.ReadAsync(tenant.TenantId, request.FormId, cancellationToken);
        return read is { IsSuccess: true, Value: { LastModifiedBy.UserId: { } editor } draft }
            ? draft with { LastModifiedByName = await names.FindNameAsync(tenant.TenantId, editor, cancellationToken) }
            : read;
    }

    public async Task<Result<DraftDiffResponse>> Handle(ReadDraftDiff request, CancellationToken cancellationToken)
    {
        var comparison = await drafts.ReadComparisonAsync(tenant.TenantId, request.FormId, cancellationToken);
        return comparison.IsSuccess ? DraftDiffResponse.From(comparison.Value) : comparison.ToErrorResult<DraftDiffResponse>();
    }
}
