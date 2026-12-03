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
/// Resumes a stopped reporting rebuild from where it stopped.
/// </summary>
public sealed class Resume(
    IMediator mediator,
    ITenantContext tenantContext,
    ICurrentUserAuthorizationService authorizationService)
    : Endpoint<ResumeRebuildRequest, Results<Accepted<RebuildView>, ProblemHttpResult>>
{
    /// <inheritdoc />
    public override void Configure()
    {
        Post("forms/{formId}/reporting/rebuilds/{rebuildId}/resume");
        Permissions(Actions.Submissions.Export, Actions.Forms.Edit);
        Summary(summary =>
        {
            summary.Summary = "Resume a reporting rebuild";
            summary.Description = "Continues a rebuild that failed as stopped from its saved cursor, as a new run. It " +
                "never deletes rows again. A forced rebuild (replace or force) requires forms.edit to resume.";
            summary.Responses[202] = "Rebuild resumed; poll GET …/rebuilds/current.";
            summary.Responses[403] = "Forbidden. Resuming a forced rebuild requires forms.edit.";
            summary.Responses[404] = "Rebuild not found.";
            summary.Responses[409] = "The rebuild is not stopped, or another rebuild is in progress (rebuild_in_progress).";
        });
        Description(builder => builder
            .Produces<RebuildView>(StatusCodes.Status202Accepted, "application/json")
            .ProducesProblem(400)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(409));
    }

    /// <inheritdoc />
    public override async Task<Results<Accepted<RebuildView>, ProblemHttpResult>> ExecuteAsync(
        ResumeRebuildRequest request,
        CancellationToken ct)
    {
        var mayForce = (await authorizationService.ValidateAccessAsync(Actions.Forms.Edit, ct)).IsSuccess;
        var result = await mediator.Send(
            new ResumeRebuildCommand(tenantContext.TenantId, request.FormId, request.RebuildId, mayForce), ct);
        return result.IsSuccess
            ? TypedResults.Accepted(RebuildEndpoints.CurrentPath(request.FormId), result.Value)
            : result.ToProblem();
    }
}

/// <summary>Validator for resuming a reporting rebuild.</summary>
public sealed class ResumeRebuildValidator : Validator<ResumeRebuildRequest>
{
    /// <summary>Builds the rules.</summary>
    public ResumeRebuildValidator()
    {
        RuleFor(request => request.FormId).GreaterThan(0);
        RuleFor(request => request.RebuildId).GreaterThan(0);
    }
}

/// <summary>Request to resume a reporting rebuild.</summary>
public sealed class ResumeRebuildRequest
{
    /// <summary>The form.</summary>
    public long FormId { get; init; }

    /// <summary>The stopped rebuild.</summary>
    public long RebuildId { get; init; }
}
