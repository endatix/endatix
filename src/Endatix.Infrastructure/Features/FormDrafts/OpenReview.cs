using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Identity.Authentication;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class OpenReview(ReviewStore store, ReviewAccess access, BrowserReviewConsent consent)
{
    internal sealed record Open(Guid ReviewId, ConfirmDraftReview? Confirmation);
    private sealed record Opened(ReviewCaller Caller, DraftReview Review, ReviewAuthorityCheck Check, ConfirmDraftReview? Confirmation, Guid AssertionId = default);

    internal async Task<Result<DraftReviewView>> RunAsync(ReviewCaller caller, Open request, CancellationToken ct)
    {
        var result = await AttemptAsync(caller, request, ct);
        // The conditional Forms writer may concede the first head insert to this same review.
        // Re-enter authorization on a fresh snapshot to distinguish its receipt from a peer edit.
        return request.Confirmation is not null && result.Existing?.ErrorCode == "stale_review_base"
            ? await AttemptAsync(caller, request, ct) : result;
    }

    private Task<Result<DraftReviewView>> AttemptAsync(ReviewCaller caller, Open request, CancellationToken ct) =>
        access.AuthorizeAsync((caller, request.Confirmation is not null), async check =>
        {
            var proposal = await store.FindAsync(caller.Owner, request.ReviewId, ct);
            if (proposal is null)
            {
                return Result<DraftReviewView>.NotFound("Review not found.");
            }
            var active = await check.CheckAsync((proposal.Request.Login, request.Confirmation is not null), ct);
            return active.IsSuccess ? await VisitAsync(new(caller, proposal, check, request.Confirmation), ct) : active.ToErrorResult<DraftReviewView>();
        }, ct);

    private async Task<Result<DraftReviewView>> VisitAsync(Opened page, CancellationToken ct)
    {
        var review = page.Review;
        if (review.Receipt is null && DateTimeOffset.UtcNow >= review.ExpiresAt)
        {
            return ReviewViews.Status(review, "expired");
        }
        if (page.Confirmation is { } confirm)
        {
            var assertion = consent.Verify(review, page.Caller, confirm);
            if (!assertion.IsSuccess)
            {
                return assertion.ToErrorResult<DraftReviewView>();
            }
            page = page with { AssertionId = assertion.Value };
        }
        return await DisplayOrSaveAsync(page, ct);
    }

    private async Task<Result<DraftReviewView>> DisplayOrSaveAsync(Opened page, CancellationToken ct)
    {
        if (page.Review.Receipt is not null)
        {
            return ReviewViews.Accepted(page.Review);
        }
        var head = await store.ReadHeadAsync(page.Caller.Owner, ct);
        return head.IsSuccess ? await VisitCurrentAsync(page, head.Value, ct) : head.ToErrorResult<DraftReviewView>();
    }

    private async Task<Result<DraftReviewView>> VisitCurrentAsync(Opened page, ReviewBase head, CancellationToken ct)
    {
        var review = page.Review;
        if (head != review.Edit.Source)
        {
            return ReviewViews.Status(review, "stale");
        }
        if (page.Confirmation is not { } confirm)
        {
            return ReviewViews.Display(review);
        }
        var caller = page.Caller;
        var accepted = review.Confirm(new(caller.Owner, caller.Login, review.Id, confirm.Binding, confirm.Version), head, DateTimeOffset.UtcNow);
        return accepted.IsSuccess ? await CommitAsync(page, accepted.Value, ct) : accepted.ToErrorResult<DraftReviewView>();
    }

    private async Task<Result<DraftReviewView>> CommitAsync(Opened page, DraftReceiptRequest input, CancellationToken ct)
    {
        var write = await store.SaveAsync(page.Review, (new(page.Caller.Owner, input), page.AssertionId), ct);
        if (!write.IsSuccess)
        {
            return write;
        }
        // Waiting for the draft can outlast the approval. A refusal here rolls the receipt and draft back together.
        var active = await page.Check.CheckAsync((page.Review.Request.Login, true), ct);
        if (!active.IsSuccess)
        {
            return active;
        }
        var fresh = consent.Verify(page.Review, page.Caller, page.Confirmation!);
        return fresh.IsSuccess ? write : fresh.ToErrorResult<DraftReviewView>();
    }
}
