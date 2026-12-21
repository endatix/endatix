using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormPublications;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>The draft version whose check run to read, named in If-Match (and If-Draft-Baseline at version zero).</summary>
[Experimental("ENDATIX0009")]
public sealed class LatestCheckRequest : DraftWriteRequest;

/// <summary>Validates the form ID.</summary>
[Experimental("ENDATIX0009")]
public sealed class LatestCheckValidator : Validator<LatestCheckRequest>
{
    /// <summary>Require a positive form ID.</summary>
    public LatestCheckValidator() => RuleFor(x => x.FormId).GreaterThan(0);
}

/// <summary>Reads the latest check run of the draft version named in If-Match.</summary>
[Experimental("ENDATIX0009")]
public sealed class LatestCheck(IMediator mediator) : Endpoint<LatestCheckRequest, Results<Ok<PublicationModel>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/publications/latest-check");
        Permissions(Actions.Forms.View);
        Summary(s =>
        {
            s.Summary = "Read the latest publication check of a form draft";
            s.Responses[200] = "The latest check run of this draft version, finished or not.";
            s.Responses[400] = "Invalid form ID or headers.";
            s.Responses[404] = "Form not found, or no check run exists for this draft version.";
            s.Responses[412] = "The draft changed: the problem carries the current draft and its ETag.";
            s.Responses[428] = "Version zero needs If-Draft-Baseline.";
            s.Responses[503] = "The form's draft is busy (errorCode draft_busy, with Retry-After).";
            PublicationHeaders.DescribeUnavailable(s);
        });
        Description(b => b.Produces<PublicationModel>().ProducesProblem(400).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<PublicationModel>, ProblemHttpResult>> ExecuteAsync(LatestCheckRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        if (DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) is { } invalid)
        {
            return invalid;
        }
        var result = await mediator.Send(new ReadLatestCheck(req.FormId, version, baseline), ct);
        if (result is StaleCheckObservation stale)
        {
            return DraftPrecondition.Stale(stale.CurrentDraft, HttpContext.Response);
        }
        return result.IsSuccess ? TypedResults.Ok(result.Value.ToModel()) : PublicationHeaders.Problem(result, HttpContext.Response);
    }
}
