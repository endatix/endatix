using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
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
    /// <summary>Operation ID returned by start.</summary>
    public long PublicationId { get; set; }
}

/// <summary>Validate the form and operation IDs on the polling URL.</summary>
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

/// <summary>Read a publication's current status and result.</summary>
[Experimental("ENDATIX0009")]
public sealed class Get(IMediator mediator, PublicationAvailability availability) : Endpoint<PublicationRequest, Results<Ok<PublicationView>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/publications/{publicationId}");
        Permissions(Actions.Forms.PUBLISH);
        Description(b => b.Produces<PublicationView>().ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(503));
        Summary(s =>
        {
            s.Summary = "Follow a form publication";
            s.Responses[200] = "The publication status and result.";
            s.Responses[400] = "The form or publication ID is invalid.";
            s.Responses[403] = "Publication permission is required.";
            s.Responses[404] = "The publication was not found.";
            s.Responses[503] = "Publication status is busy or published definition ownership requires reconciliation.";
        });
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<PublicationView>, ProblemHttpResult>> ExecuteAsync(PublicationRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        if (!availability.Enabled)
        {
            return Result.NotFound("Publication is not enabled.").ToProblem();
        }
        return TypedResultsBuilder.FromResult(await mediator.Send(new ReadPublication(req.FormId, req.PublicationId), ct));
    }
}
