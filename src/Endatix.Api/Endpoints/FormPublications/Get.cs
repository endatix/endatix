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

/// <summary>A publication on a particular form.</summary>
[Experimental("ENDATIX0009")]
public sealed class PublicationRequest : DraftRequest
{
    /// <summary>The publication ID start returned.</summary>
    public long PublicationId { get; set; }
}

/// <summary>Validates the form and publication IDs on the status URL.</summary>
[Experimental("ENDATIX0009")]
public sealed class PublicationValidator : Validator<PublicationRequest>
{
    /// <summary>Require positive IDs.</summary>
    public PublicationValidator()
    {
        RuleFor(x => x.FormId).GreaterThan(0);
        RuleFor(x => x.PublicationId).GreaterThan(0);
    }
}

/// <summary>Reads a publication's or check run's current stage and result.</summary>
[Experimental("ENDATIX0009")]
public sealed class Get(IMediator mediator) : Endpoint<PublicationRequest, Results<Ok<PublicationModel>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/publications/{publicationId}");
        Permissions(Actions.Forms.Publish);
        Summary(s =>
        {
            s.Summary = "Follow a form publication";
            s.Responses[200] = "The publication's stage and result; completedAt is set once it ends.";
            s.Responses[400] = "The form or publication ID is invalid.";
            s.Responses[403] = "The forms.publish permission is required.";
            s.Responses[404] = "The publication was not found.";
            s.Responses[503] = "The status read is busy (errorCode publication_busy, with Retry-After).";
            PublicationHeaders.DescribeUnavailable(s);
        });
        Description(b => b.Produces<PublicationModel>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<PublicationModel>, ProblemHttpResult>> ExecuteAsync(PublicationRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var result = await mediator.Send(new ReadPublication(req.FormId, req.PublicationId), ct);
        return result.IsSuccess ? TypedResults.Ok(result.Value.ToModel()) : PublicationHeaders.Problem(result, HttpContext.Response);
    }
}
