using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class PrepareReview(ReviewStore store, ReviewAccess access, DraftReviewEvaluator evaluator)
{
    private sealed record Preparation(ReviewRequest Request, DraftReviewView? Existing, ReviewBase? Head);

    internal async Task<Result<DraftReviewView>> RunAsync(ReviewCaller caller, DraftReceiptRequest input, CancellationToken ct)
    {
        var request = new ReviewRequest(caller.Owner, caller.Login, input);
        var read = await access.RunAsync(caller, _ => ReadAsync(request, ct), ct);
        if (!read.IsSuccess)
        {
            return read.ToErrorResult<DraftReviewView>();
        }
        if (read.Value.Existing is { } existing)
        {
            return existing;
        }
        return await EvaluateAsync(caller, read.Value, ct);
    }

    private async Task<Result<DraftReviewView>> EvaluateAsync(ReviewCaller caller, Preparation preparation, CancellationToken ct)
    {
        var request = preparation.Request;
        var head = preparation.Head!;
        var valid = ReviewJson.Validate(head, request.Input);
        if (!valid.IsSuccess)
        {
            return valid;
        }
        var evaluation = await evaluator.EvaluateAsync(new(request.Owner, request.Input), head, ct);
        return evaluation.IsSuccess
            ? await access.RunAsync(caller, _ => FreezeAsync(request, new(head, evaluation.Value), ct), ct)
            : evaluation.ToErrorResult<DraftReviewView>();
    }

    private async Task<Result<Preparation>> ReadAsync(ReviewRequest request, CancellationToken ct)
    {
        if (await store.FindPreparationAsync(request, ct) is { } previous)
        {
            return await ReplayAsync(request, previous, ct);
        }
        var head = await store.ReadHeadAsync(request.Owner, ct);
        if (head.IsSuccess && head.Value.Version != request.Input.Version)
        {
            return Stale();
        }
        return head.Map(value => new Preparation(request, null, value));
    }

    private async Task<Result<Preparation>> ReplayAsync(ReviewRequest request, DraftReview previous, CancellationToken ct)
    {
        var exact = previous.Replay(request);
        if (!exact.IsSuccess)
        {
            return exact.ToErrorResult<Preparation>();
        }
        var view = ReviewViews.Prepared(previous);
        if (view.Status == "pending")
        {
            var current = await store.ReadHeadAsync(request.Owner, ct);
            if (!current.IsSuccess)
            {
                return current.ToErrorResult<Preparation>();
            }
            view = current.Value == previous.Edit.Source ? view : ReviewViews.Status(previous, "stale");
        }
        return new Preparation(request, view, null);
    }

    internal static Result Stale() => Result.Conflict(new ExistingResource("stale_review_base", "baseVersion", ""),
        "The reviewed draft has changed.");

    private async Task<Result<DraftReviewView>> FreezeAsync(ReviewRequest request, EvaluatedDraft edit, CancellationToken ct)
    {
        var latest = await ReadAsync(request, ct);
        if (!latest.IsSuccess)
        {
            return latest.ToErrorResult<DraftReviewView>();
        }
        if (latest.Value.Existing is { } existing)
        {
            return existing;
        }
        if (latest.Value.Head != edit.Source)
        {
            return Stale();
        }
        var named = edit with { FormName = await store.NameAsync(request.Owner, ct) };
        var proposal = DraftReview.Prepare(request, named, DateTimeOffset.UtcNow);
        return proposal.IsSuccess ? await store.InsertAsync(proposal.Value, ct) : proposal.ToErrorResult<DraftReviewView>();
    }
}
