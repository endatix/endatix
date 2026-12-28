using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>The form whose unfinished publication to find.</summary>
[Experimental("ENDATIX0009")]
public sealed class RunningRequest : DraftRequest;

/// <summary>Validates the form ID.</summary>
[Experimental("ENDATIX0009")]
public sealed class RunningValidator : Validator<RunningRequest>
{
    /// <summary>Require a positive form ID.</summary>
    public RunningValidator() => RuleFor(x => x.FormId).GreaterThan(0);
}

/// <summary>Finds a form's unfinished publication.</summary>
[Experimental("ENDATIX0009")]
public sealed class Running(IMediator mediator) : Endpoint<RunningRequest, Results<Ok<PublicationModel>, NoContent, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/publications/running");
        Permissions(Actions.Forms.Publish);
        Summary(s =>
        {
            s.Summary = "Find a form's running publication";
            s.Responses[200] = "The unfinished publication, as its status URL returns it.";
            s.Responses[204] = "The form has no unfinished publication.";
            s.Responses[400] = "The form ID is invalid.";
            s.Responses[403] = "The forms.publish permission is required.";
            s.Responses[404] = "Form not found.";
            s.Responses[503] = "The status read is busy (errorCode publication_busy, with Retry-After).";
            PublicationHeaders.DescribeUnavailable(s);
        });
        Description(b => b.Produces<PublicationModel>().Produces(204).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<PublicationModel>, NoContent, ProblemHttpResult>> ExecuteAsync(RunningRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var result = await mediator.Send(new ReadRunningPublication(req.FormId), ct);
        if (result.IsNoContent())
        {
            return TypedResults.NoContent();
        }
        return result.IsSuccess ? TypedResults.Ok(result.Value.ToModel()) : PublicationHeaders.Problem(result, HttpContext.Response);
    }
}
