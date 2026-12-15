using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Checks the current editable survey without saving or publishing it.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class Checks(IMediator mediator) : Endpoint<DraftRequest, Results<Ok<FormCheckReport>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Post("forms/{formId}/draft/checks");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = "Check a form draft before publication";
            s.Responses[200] = "Findings for the returned draftVersion (the draft's Version) and content hash.";
            s.Responses[400] = "Invalid form ID.";
            s.Responses[404] = "Form not found.";
            s.Responses[409] = "The form's published version numbers need reconciliation (errorCode number_reconciliation_required).";
            s.Responses[503] = "The form's draft is busy (errorCode draft_busy, with Retry-After).";
            DraftHeaders.DescribeUnavailable(s);
        });
        Description(b => b.Produces<FormCheckReport>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<FormCheckReport>, ProblemHttpResult>> ExecuteAsync(DraftRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var result = await mediator.Send(new CheckDraft(req.FormId), ct);
        return result.IsSuccess ? TypedResults.Ok(result.Value) : DraftHeaders.Problem(result, HttpContext.Response);
    }
}
