using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class FormDraftReviews(ReviewCallerReader callers, PrepareReview prepare, OpenReview open) : IFormDraftReviews
{
    public async Task<Result<DraftReviewView>> PrepareAsync(long formId, DraftReceiptRequest input, CancellationToken ct)
    {
        var caller = await callers.ReadAsync(formId);
        return caller.IsSuccess ? await prepare.RunAsync(caller.Value, input, ct) : caller.ToErrorResult<DraftReviewView>();
    }

    public Task<Result<DraftReviewView>> InspectAsync(long formId, Guid reviewId, CancellationToken ct) =>
        OpenAsync((formId, reviewId), null, ct);

    public Task<Result<DraftReviewView>> ConfirmAsync(long formId, ConfirmDraftReview confirmation, CancellationToken ct) =>
        OpenAsync((formId, confirmation.ReviewId), confirmation, ct);

    private async Task<Result<DraftReviewView>> OpenAsync((long FormId, Guid Id) target, ConfirmDraftReview? confirmation, CancellationToken ct)
    {
        var caller = await callers.ReadAsync(target.FormId);
        return caller.IsSuccess ? await open.RunAsync(caller.Value, new(target.Id, confirmation), ct) : caller.ToErrorResult<DraftReviewView>();
    }
}
