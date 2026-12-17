using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftWriter(IFormDraftSession session, ITenantContext tenant, IActorAccessor actor, IDateTimeProvider clock) :
    ICommandHandler<ReplaceDraft, Result<DraftResponse>>,
    ICommandHandler<AppendDraft, Result<DraftAppended>>,
    ICommandHandler<DiscardDraft, Result<DraftResponse>>
{
    public Task<Result<DraftResponse>> Handle(ReplaceDraft request, CancellationToken cancellationToken) =>
        WriteAsync(request, ResponseAsync, cancellationToken);

    public Task<Result<DraftAppended>> Handle(AppendDraft request, CancellationToken cancellationToken) =>
        WriteAsync(request, AppendedAsync, cancellationToken);

    // The endpoint checks the token's shape. A guarded discard holds the live target until it commits.
    public Task<Result<DraftResponse>> Handle(DiscardDraft request, CancellationToken cancellationToken) =>
        request.LiveTargetToken is null
            ? WriteAsync(request, ResponseAsync, cancellationToken)
            : LockedAsync(request, ResponseAsync, cancellationToken);

    private Task<Result<T>> WriteAsync<T>(WriteDraft request, Respond<T> respond, CancellationToken ct) =>
        request.ExpectedVersion == 0
            ? LockedAsync(request, respond, ct)
            : UnlockedAsync(request, respond, ct);

    // The unlocked save opens no transaction of its own, so a deadlock victim wrote nothing.
    private async Task<Result<T>> UnlockedAsync<T>(WriteDraft request, Respond<T> respond, CancellationToken ct)
    {
        try
        {
            return await AttemptAsync(session.Repository, request, respond, ct);
        }
        catch (DeadlockVictimException)
        {
            return Result.Unavailable(DraftErrors.WRITE_ROLLED_BACK);
        }
    }

    private Task<Result<T>> LockedAsync<T>(WriteDraft request, Respond<T> respond, CancellationToken ct) =>
        session.WriteLockedAsync((tenant.TenantId, request.FormId), repo => AttemptAsync(repo, request, respond, ct), ct);

    private async Task<Result<T>> AttemptAsync<T>(IFormDraftRepository repo, WriteDraft request, Respond<T> respond, CancellationToken ct)
    {
        var attempt = new DraftWriteAttempt(repo, tenant.TenantId, () => new DraftWrite(actor.Current, DraftChannels.API, clock.UtcNow.UtcDateTime));
        var saved = await attempt.ApplyAsync(request, ct);
        return saved.IsSuccess ? await respond(repo, saved.Value, ct) : saved.ToErrorResult<T>();
    }

    private delegate Task<Result<T>> Respond<T>(IFormDraftRepository repo, DraftSaved saved, CancellationToken ct);

    private static async Task<Result<DraftResponse>> ResponseAsync(IFormDraftRepository repo, DraftSaved saved, CancellationToken ct)
    {
        var live = saved.Live ?? await repo.ImportLiveAsync(saved.Target, ct);
        var number = await repo.ActiveNumberAsync(saved.Target, ct);
        var history = await repo.ReadHistoryAsync(saved.Head, ct);
        return DraftResponse.From(saved.Head, new DraftLive(saved.Target.ActiveDefinitionId, number, live), history);
    }

    private static Task<Result<DraftAppended>> AppendedAsync(IFormDraftRepository repo, DraftSaved saved, CancellationToken ct)
    {
        var since = checked((int)(saved.Head.Version - saved.LatestSnapshot!.Value));
        return Task.FromResult(Result<DraftAppended>.Success(new DraftAppended(saved.Head.Version, saved.Head.ContentHash, since)));
    }
}
