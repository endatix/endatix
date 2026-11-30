using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Prepares an exact draft edit for independent review.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public sealed class PrepareReview(IFormDraftReviews reviews) : EndpointWithoutRequest<IResult>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/draft/reviews");
        Permissions(Actions.Forms.Edit);
        Description(b => b.Accepts<ReviewHttp.PrepareBody>("application/json").Produces<DraftReviewView>(201).Produces<DraftReviewView>()
            .ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<IResult> ExecuteAsync(CancellationToken ct)
    {
        if (!ReviewHttp.Route(HttpContext, out var id))
        {
            return ReviewHttp.Missing();
        }
        if (EntityTagHeader.ReadIfMatch(HttpContext.Request.Headers.IfMatch, out var version) is { } missing)
        {
            return missing;
        }
        var key = DraftOperationKey.Require(HttpContext.Request.Headers);
        if (!key.IsSuccess)
        {
            return key.ToProblem();
        }
        var input = await ReviewHttp.PrepareInput(HttpContext.Request, ct);
        return input.IsSuccess ? ReviewHttp.Reply(HttpContext, await reviews.PrepareAsync(id,
            new(key.Value, version, input.Value.OperationsJson, input.Value.JsonData), ct)) : input.ToProblem();
    }
}
