using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.Submissions.Stats;
using Endatix.Infrastructure.Identity.Authentication;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.Submissions;

/// <summary>The form whose submissions are counted.</summary>
[Experimental("ENDATIX0011")]
public sealed class SubmissionStatsRequest
{
    /// <summary>The form ID from the route.</summary>
    public long FormId { get; set; }
}

/// <summary>Checks the form ID before reading statistics.</summary>
[Experimental("ENDATIX0011")]
public sealed class SubmissionStatsValidator : Validator<SubmissionStatsRequest>
{
    /// <summary>Accepts positive form IDs.</summary>
    public SubmissionStatsValidator() => RuleFor(request => request.FormId).GreaterThan(0);
}

/// <summary>Reads completion counts without exposing submission answers.</summary>
[Experimental("ENDATIX0011")]
public sealed class GetStats(IMediator mediator) : Endpoint<SubmissionStatsRequest, Results<Ok<SubmissionStats>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/submissions/stats");
        Permissions(Actions.Submissions.View);
        Options(OAuthProductScope.ReadSubmissions.Attach);
        Summary(s =>
        {
            s.Summary = "Count visible non-test submissions by completion";
            s.Responses[200] = "Total, complete and incomplete submission counts.";
            s.Responses[400] = "Invalid form ID.";
            s.Responses[403] = "An authorized tenant is required.";
            s.Responses[404] = "Form not found.";
        });
        Description(b => b.Produces<SubmissionStats>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<SubmissionStats>, ProblemHttpResult>> ExecuteAsync(SubmissionStatsRequest req, CancellationToken ct)
    {
        var result = await mediator.Send(new ReadSubmissionStats(req.FormId), ct);
        return TypedResultsBuilder.FromResult(result).SetTypedResults<Ok<SubmissionStats>, ProblemHttpResult>();
    }
}
