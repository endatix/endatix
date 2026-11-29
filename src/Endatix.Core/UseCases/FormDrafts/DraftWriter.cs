using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class DraftWriter(IFormDraftSession session, ITenantContext tenant, IActorAccessor actor, IDateTimeProvider clock) :
    ICommandHandler<ReplaceDraft, Result<DraftResponse>>,
    ICommandHandler<AppendDraft, Result<DraftResponse>>,
    ICommandHandler<DiscardDraft, Result<DraftResponse>>
{
    public Task<Result<DraftResponse>> Handle(ReplaceDraft request, CancellationToken cancellationToken) =>
        WriteAsync(request, cancellationToken);

    public Task<Result<DraftResponse>> Handle(AppendDraft request, CancellationToken cancellationToken) =>
        WriteAsync(request, cancellationToken);

    public Task<Result<DraftResponse>> Handle(DiscardDraft request, CancellationToken cancellationToken)
    {
        if (request.LiveTargetToken is not { } token)
        {
            return WriteAsync(request, cancellationToken);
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

    private Task<Result<DraftResponse>> WriteAsync(WriteDraft request, CancellationToken ct) =>
        request.ExpectedVersion == 0
            ? LockedAsync(request, ct)
            : Attempt(session.Repository).ApplyAsync(request, ct);
}
