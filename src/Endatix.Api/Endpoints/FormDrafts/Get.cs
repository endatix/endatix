using Endatix.Api.Common;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Identifies the form whose draft is read or written.</summary>
public class DraftRequest
{
    /// <summary>The form ID from the route.</summary>
    public long FormId { get; set; }
}

/// <summary>Validates the draft route.</summary>
public sealed class DraftRequestValidator : Validator<DraftRequest>
{
    /// <summary>Requires a positive form ID.</summary>
    public DraftRequestValidator() => RuleFor(x => x.FormId).GreaterThan(0);
}

/// <summary>Reads a draft with its current ETag without creating a draft row.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class Get(IMediator mediator) : Endpoint<DraftRequest, Results<Ok<DraftResponse>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/draft");
        Permissions(Actions.Forms.View);
        Summary(s =>
        {
            s.Summary = "Read a form draft";
            s.Description = "Before the first write the response is version 0, the live survey, and the baselineToken " +
                "the first write sends in If-Draft-Baseline. When a live definition exists, liveTargetToken is the value a " +
                "guarded discard sends in If-Live-Target.";
            s.Responses[200] = "The draft and its ETag.";
            s.Responses[400] = "Invalid form ID.";
            s.Responses[404] = "Form not found.";
            s.Responses[409] = "The form's published version numbers need reconciliation (errorCode number_reconciliation_required).";
            s.Responses[503] = "The form's draft is busy (errorCode draft_busy, with Retry-After).";
            DraftHeaders.DescribeRead(s);
        });
        Description(b => b.Produces<DraftResponse>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<DraftResponse>, ProblemHttpResult>> ExecuteAsync(DraftRequest req, CancellationToken ct)
    {
        var result = await mediator.Send(new ReadDraft(req.FormId), ct);
        if (!result.IsSuccess)
        {
            return DraftHeaders.Problem(result, HttpContext.Response);
        }
        EntityTagHeader.SetETag(HttpContext.Response, result.Value.Version);
        return TypedResults.Ok(result.Value);
    }
}
