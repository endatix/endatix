using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class ReviewStore(AppDbContext db, ISender sender, DraftReceiptStore receipts)
{
    private IQueryable<DraftReview> Owned(DraftReceiptOwner owner) => db.DraftReviews.Where(r =>
        r.TenantId == owner.TenantId && r.FormId == owner.FormId && r.UserId == owner.UserId
        && db.Forms.Any(form => form.Id == r.FormId && form.TenantId == owner.TenantId && !form.IsDeleted));

    internal Task<DraftReview?> FindAsync(DraftReceiptOwner owner, Guid reviewId, CancellationToken ct) =>
        Owned(owner).SingleOrDefaultAsync(r => r.Id == reviewId, ct);

    internal Task<DraftReview?> FindPreparationAsync(ReviewRequest request, CancellationToken ct) =>
        Owned(request.Owner).SingleOrDefaultAsync(r => r.OperationKey == request.Input.Key, ct);

    internal async Task<Result<ReviewBase>> ReadHeadAsync(DraftReceiptOwner owner, CancellationToken ct)
    {
        var read = await sender.Send(new ReadDraft(owner.FormId), ct);
        return read.Map(d => new ReviewBase(d.Version, d.JsonData, d.ContentHash) { BaselineToken = d.BaselineToken });
    }

    internal Task<string> NameAsync(DraftReceiptOwner owner, CancellationToken ct) => db.Forms
        .Where(f => f.Id == owner.FormId && f.TenantId == owner.TenantId).Select(f => f.Name).SingleAsync(ct);

    internal async Task<Result<DraftReviewView>> InsertAsync(DraftReview review, CancellationToken ct)
    {
        _ = db.DraftReviews.Add(review);
        _ = await db.SaveChangesAsync(ct);
        return Result<DraftReviewView>.Created(ReviewViews.Prepared(review));
    }

    internal async Task<Result<DraftReviewView>> SaveAsync(DraftReview review, (ScopedDraftRequest Request, Guid AssertionId) approval, CancellationToken ct)
    {
        var input = approval.Request.Input;
        var command = new ReplaceDraft(review.FormId, input.Version, input.JsonData!)
        {
            BaselineToken = review.Edit.Source.BaselineToken
        };
        var write = await sender.Send(command, ct);
        if (!write.IsSuccess)
        {
            return write.Status == ResultStatus.Conflict ? PrepareReview.Stale() : write.ToErrorResult<DraftReviewView>();
        }
        var acceptance = review.RecordAcceptance(receipts.TrackReceipt(approval.Request, write.Value), approval.AssertionId);
        if (!acceptance.IsSuccess)
        {
            return acceptance;
        }
        _ = await db.SaveChangesAsync(ct);
        return ReviewViews.Accepted(review);
    }
}

internal static class ReviewViews
{
    internal static DraftReviewView Status(DraftReview review, string status) =>
        new(status, review.Id, BrowserReviewConsent.Number(review.FormId), BrowserReviewConsent.Number(review.Request.Input.Version));

    internal static DraftReviewView Prepared(DraftReview review)
    {
        if (review.Receipt is not null)
        {
            return Accepted(review);
        }
        return DateTimeOffset.UtcNow >= review.ExpiresAt ? Status(review, "expired")
            : Status(review, "pending") with { ExpiresAt = review.ExpiresAt.UtcDateTime };
    }

    internal static DraftReviewView Accepted(DraftReview review) => Status(review, review.Receipt!.Outcome!)
        with
    { Version = BrowserReviewConsent.Number(review.Receipt.Version), ContentHash = review.Receipt.ContentHash };

    internal static DraftReviewView Display(DraftReview review)
    {
        var current = Prepared(review);
        return current.Status == "pending" ? current with
        {
            FormName = review.Edit.FormName,
            OperationsJson = review.Request.Input.OperationInput,
            Binding = review.Binding,
            Findings = review.Edit.Evaluation.Findings
        } : current;
    }
}
