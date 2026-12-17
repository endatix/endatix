using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftReader(IFormDraftRepository drafts, ITenantContext tenant) : IQueryHandler<ReadDraft, Result<DraftResponse>>
{
    public Task<Result<DraftResponse>> Handle(ReadDraft request, CancellationToken cancellationToken) =>
        drafts.ReadAsync(tenant.TenantId, request.FormId, cancellationToken);
}
