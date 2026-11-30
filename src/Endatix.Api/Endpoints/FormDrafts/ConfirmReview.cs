using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using IResult = Microsoft.AspNetCore.Http.IResult;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Accepts an independently authenticated approval for the displayed review.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public sealed class ConfirmReview(IFormDraftReviews reviews) : EndpointWithoutRequest<IResult>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/draft/reviews/{reviewId}/confirm");
        Permissions(Actions.Forms.Edit);
        Description(b => b.Accepts<ReviewHttp.ConfirmBody>("application/json").Produces<DraftReviewView>().ProducesProblem(400)
            .ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(410).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<IResult> ExecuteAsync(CancellationToken ct)
    {
        if (!ReviewHttp.Route(HttpContext, out var id, out var reviewId))
        {
            return ReviewHttp.Missing();
        }
        var headers = HttpContext.Request.Headers;
        if (EntityTagHeader.ReadIfMatch(headers.IfMatch, out var version) is { } missing)
        {
            return missing;
        }
        if (!headers.TryGetValue(ReviewHttp.AssertionHeader, out var assertion) || assertion.Count != 1)
        {
            return Result.Forbidden().ToProblem();
        }
        var body = await ReviewHttp.ConfirmInput(HttpContext.Request, ct);
        return body.IsSuccess ? ReviewHttp.Reply(HttpContext, await reviews.ConfirmAsync(id,
            new(reviewId, version, body.Value.Binding, assertion.ToString()), ct), confirming: true) : body.ToProblem();
    }
}
