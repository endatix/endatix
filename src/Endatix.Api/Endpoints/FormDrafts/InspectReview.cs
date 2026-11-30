using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Inspects the stored operation text and findings, or the original receipt.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public sealed class InspectReview(IFormDraftReviews reviews) : EndpointWithoutRequest<IResult>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/draft/reviews/{reviewId}");
        Permissions(Actions.Forms.View);
        Description(b => b.Produces<DraftReviewView>().ProducesProblem(403).ProducesProblem(404).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<IResult> ExecuteAsync(CancellationToken ct) => ReviewHttp.Route(HttpContext, out var formId, out var reviewId)
        ? ReviewHttp.Reply(HttpContext, await reviews.InspectAsync(formId, reviewId, ct)) : ReviewHttp.Missing();
}
