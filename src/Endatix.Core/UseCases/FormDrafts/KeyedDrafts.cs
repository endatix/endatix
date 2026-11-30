using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using MediatR;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>Replace the draft once, or replay its original acknowledgement.</summary>
[Experimental("ENDATIX0007")]
public sealed record KeyedReplaceDraft(long Id, DraftReceiptRequest Request) : WriteDraft(Id, Request.Version);

/// <summary>Recover an acknowledgement without evaluating or submitting a replacement.</summary>
[Experimental("ENDATIX0007")]
public sealed record RecoverDraftReceipt(long FormId, DraftReceiptRequest Request) : IQuery<Result<DraftResponse>>;

/// <summary>A receipt request in the authenticated caller's namespace.</summary>
[Experimental("ENDATIX0007")]
public sealed record ScopedDraftRequest(DraftReceiptOwner Owner, DraftReceiptRequest Input);

/// <summary>Owns consistent reads and atomic saves of conditional draft acknowledgements.</summary>
[Experimental("ENDATIX0007")]
public interface IDraftReceiptStore
{
    /// <summary>Looks up an exact authorized acknowledgement.</summary>
    Task<Result<DraftResponse>> RecoverAsync(ScopedDraftRequest request, CancellationToken ct);

    /// <summary>Commits the original conditional write and its acknowledgement in the same transaction.</summary>
    Task<Result<DraftResponse>> SaveAsync(ScopedDraftRequest request,
        Func<CancellationToken, Task<Result<DraftResponse>>> write, CancellationToken ct);
}

internal sealed class KeyedDrafts(IDraftReceiptStore receipts, ITenantContext tenant, IActorAccessor actor, ISender sender) :
    ICommandHandler<KeyedReplaceDraft, Result<DraftResponse>>,
    IQueryHandler<RecoverDraftReceipt, Result<DraftResponse>>
{
    private DraftReceiptOwner? Owner(long formId) => actor.Current.UserId is > 0 and long userId && tenant.TenantId > 0
        ? new(tenant.TenantId, formId, userId) : null;

    public async Task<Result<DraftResponse>> Handle(KeyedReplaceDraft command, CancellationToken cancellationToken)
    {
        if (Owner(command.FormId) is not { } owner)
        {
            return Result.Forbidden();
        }

        if (command.ExpectedVersion == 0 && string.IsNullOrEmpty(command.BaselineToken))
        {
            return Result.Invalid(new ValidationError("A version-zero replacement requires the reviewed baseline."));
        }
        var request = command.Request with { BaselineToken = command.BaselineToken };
        return await receipts.SaveAsync(new(owner, request),
            token => sender.Send(new ReplaceDraft(owner.FormId, request.Version, request.JsonData!)
            { BaselineToken = command.BaselineToken }, token), cancellationToken);
    }

    public async Task<Result<DraftResponse>> Handle(RecoverDraftReceipt query, CancellationToken cancellationToken) =>
        Owner(query.FormId) is { } owner
            ? await receipts.RecoverAsync(new(owner, query.Request), cancellationToken)
            : Result.Forbidden();
}
