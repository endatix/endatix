using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Modules.Reporting.Features.Rebuilds;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Reporting.Endpoints.Forms.Rebuilds;

/// <summary>
/// Reads the form's latest reporting rebuild, which the Hub polls while it runs.
/// </summary>
public sealed class GetCurrent(IMediator mediator, ITenantContext tenantContext)
    : Endpoint<GetCurrentRebuildRequest, Results<Ok<RebuildView>, ProblemHttpResult>>
{
    /// <inheritdoc />
    public override void Configure()
    {
        Get("forms/{formId}/reporting/rebuilds/current");
        Permissions(Actions.Submissions.Export, Actions.Forms.Edit);
        Summary(summary =>
        {
            summary.Summary = "Get the current reporting rebuild";
            summary.Description = "Returns the form's latest rebuild: its status (queued, running, completed or failed), " +
                "why it failed (stopped, which resumes, or submissionsFailed), its scope and counts, up to 50 failed " +
                "submission ids, and the failing attempt's trace id.";
            summary.Responses[200] = "Rebuild returned.";
            summary.Responses[404] = "The form was never rebuilt.";
        });
        Description(builder => builder
            .Produces<RebuildView>(200, "application/json")
            .ProducesProblem(400)
            .ProducesProblem(404));
    }

    /// <inheritdoc />
    public override async Task<Results<Ok<RebuildView>, ProblemHttpResult>> ExecuteAsync(
        GetCurrentRebuildRequest request,
        CancellationToken ct)
    {
        var result = await mediator.Send(new GetCurrentRebuildQuery(tenantContext.TenantId, request.FormId), ct);
        return TypedResultsBuilder
            .MapResult(result, view => view)
            .SetTypedResults<Ok<RebuildView>, ProblemHttpResult>();
    }
}

/// <summary>Validator for reading the current reporting rebuild.</summary>
public sealed class GetCurrentRebuildValidator : Validator<GetCurrentRebuildRequest>
{
    /// <summary>Builds the rules.</summary>
    public GetCurrentRebuildValidator()
    {
        RuleFor(request => request.FormId).GreaterThan(0);
    }
}

/// <summary>Request to read the current reporting rebuild.</summary>
public sealed class GetCurrentRebuildRequest
{
    /// <summary>The form.</summary>
    public long FormId { get; init; }
}
