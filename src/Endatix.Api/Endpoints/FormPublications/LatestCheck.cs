using System.Diagnostics.CodeAnalysis;
using Endatix.Api.Endpoints.FormDrafts;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormPublications;

/// <summary>Read the latest check-only operation for the specified current draft.</summary>
[Experimental("ENDATIX0009")]
public sealed class LatestCheck(IMediator mediator, PublicationAvailability availability)
    : Endpoint<DraftRequest, Results<Ok<PublicationView>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms/{formId}/publications/latest-check");
        Permissions(Actions.Forms.View);
        Description(b => b.Produces<PublicationView>().ProducesProblem(400).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(412).ProducesProblem(428).ProducesProblem(503));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<PublicationView>, ProblemHttpResult>> ExecuteAsync(DraftRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        if (!availability.Enabled)
        {
            return Result.NotFound("Publication is not enabled.").ToProblem();
        }
        if (DraftPrecondition.Read(HttpContext.Request, out var version, out var baseline) is { } invalid)
        {
            return invalid;
        }
        var result = await mediator.Send(new ReadLatestCheck(req.FormId, version, baseline), ct);
        if (result is StaleCheckObservation stale)
        {
            return DraftPrecondition.Stale(stale.CurrentDraft, HttpContext.Response);
        }
        return TypedResultsBuilder.FromResult(result);
    }
}
