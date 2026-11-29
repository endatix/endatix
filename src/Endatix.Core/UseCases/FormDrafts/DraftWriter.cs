using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftWriter(IFormDraftSession session, ITenantContext tenant, IActorAccessor actor, IDateTimeProvider clock) :
    IQueryHandler<ReadDraft, Result<DraftResponse>>,
    IQueryHandler<ReadDraftDiff, Result<DraftDiffResponse>>,
    ICommandHandler<ReplaceDraft, Result<DraftResponse>>,
    ICommandHandler<AppendDraft, Result<DraftResponse>>,
    ICommandHandler<DiscardDraft, Result<DraftResponse>>
{
    public Task<Result<DraftResponse>> Handle(ReadDraft request, CancellationToken cancellationToken) =>
        Attempt(session.Repository).ReadAsync(request.FormId, cancellationToken);

    public Task<Result<DraftResponse>> Handle(ReplaceDraft request, CancellationToken cancellationToken) =>
        Attempt(session.Repository).ApplyAsync(request, cancellationToken);

    public async Task<Result<DraftDiffResponse>> Handle(ReadDraftDiff request, CancellationToken cancellationToken)
    {
        var state = await session.Repository.ReadComparisonAsync(tenant.TenantId, request.FormId, cancellationToken);
        if (!state.IsSuccess)
        {
            return state.ToErrorResult<DraftDiffResponse>();
        }
        return Compare(state.Value) with { LiveTargetToken = state.Value.LiveTargetToken };
    }

    public Task<Result<DraftResponse>> Handle(AppendDraft request, CancellationToken cancellationToken) =>
        Attempt(session.Repository).ApplyAsync(request, cancellationToken);

    public Task<Result<DraftResponse>> Handle(DiscardDraft request, CancellationToken cancellationToken)
    {
        if (request.LiveTargetToken is not { } token)
        {
            return Attempt(session.Repository).ApplyAsync(request, cancellationToken);
        }
        if (token.Length != 64 || !token.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            return Task.FromResult<Result<DraftResponse>>(Result.Invalid(new ValidationError("Supply one unquoted live target token.") { Identifier = "If-Live-Target" }));
        }
        return LockedAsync(request, cancellationToken);
    }

    private Task<Result<DraftResponse>> LockedAsync(WriteDraft request, CancellationToken ct) =>
        session.WriteLockedAsync((tenant.TenantId, request.FormId), repo => Attempt(repo).ApplyAsync(request, ct), ct);

    private DraftWriteAttempt Attempt(IFormDraftRepository repo) => new(repo, tenant.TenantId,
        () => new DraftWrite(actor.Current, DraftChannels.API, clock.UtcNow.UtcDateTime));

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
