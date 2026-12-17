using Endatix.Api.Common;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDrafts;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDrafts;

/// <summary>Identifies a form and the comparison target.</summary>
public sealed class DraftDiffRequest : DraftRequest
{
    /// <summary>The comparison target: published.</summary>
    [QueryParam]
    public string? Against { get; set; }
}

/// <summary>Only comparisons with the published version are supported.</summary>
public sealed class DraftDiffValidator : Validator<DraftDiffRequest>
{
    /// <inheritdoc/>
    public DraftDiffValidator()
    {
        Include(new DraftRequestValidator());
        RuleFor(x => x.Against).Equal("published");
    }
}

/// <summary>Display the changes from the live survey to the editor's draft.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed class GetDiff(IMediator mediator) : Endpoint<DraftDiffRequest, Results<Ok<DraftDiffResponse>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/draft/diff");
        Permissions(Actions.Forms.View);
        Summary(s =>
        {
            s.Summary = "Compare the draft with the published form";
            s.Description = "Display-only changes from the live survey to the draft; writes nothing. against=published is " +
                "required. Before the first publication publishedNumber is null and there are no changes.";
            s.Responses[200] = "The changes, the draft's ETag, the liveTargetToken a guarded discard sends in If-Live-Target, " +
                "and at version 0 the baselineToken the first write sends in If-Draft-Baseline.";
            s.Responses[400] = "Invalid form ID, or a comparison target other than published.";
            s.Responses[404] = "Form not found.";
            s.Responses[503] = "The form's draft is busy (errorCode draft_busy, with Retry-After).";
            DraftHeaders.DescribeRead(s);
        });
        Description(b => b.Produces<DraftDiffResponse>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<DraftDiffResponse>, ProblemHttpResult>> ExecuteAsync(DraftDiffRequest req, CancellationToken ct)
    {
        var result = await mediator.Send(new ReadDraftDiff(req.FormId), ct);
        if (!result.IsSuccess)
        {
            return DraftHeaders.Problem(result, HttpContext.Response);
        }
        HttpContext.Response.Headers.CacheControl = "no-store";
        EntityTagHeader.SetETag(HttpContext.Response, result.Value.Version);
        return TypedResults.Ok(result.Value);
    }
}
