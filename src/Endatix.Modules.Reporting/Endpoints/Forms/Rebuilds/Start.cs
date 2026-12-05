using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Reporting.Endpoints.Forms.Rebuilds;

/// <summary>
/// Starts a reporting rebuild of a form, which runs in the background where the host has the job queue.
/// </summary>
public sealed class Start(
    IMediator mediator,
    ITenantContext tenantContext,
    IUserContext userContext,
    ICurrentUserAuthorizationService authorizationService)
    : Endpoint<StartRebuildRequest, Results<Accepted<RebuildView>, ProblemHttpResult>>
{
    /// <inheritdoc />
    public override void Configure()
    {
        Post("forms/{formId}/reporting/rebuilds");
        Permissions(Actions.Submissions.Export, Actions.Forms.Edit);
        Summary(summary =>
        {
            summary.Summary = "Start a reporting rebuild";
            summary.Description = "Prepares the form's reporting rows for export as a rebuild the server keeps, so every " +
                "tab and user sees its state. replace=true is a Full recompile: it replaces the schema and deletes the " +
                "form's rows in the same transaction that records the rebuild, then flattens every submission again. " +
                "force=true flattens every submission again without deleting. scopes picks completed, incomplete or both " +
                "(the default). Poll GET …/rebuilds/current until it is completed or failed. replace or force requires " +
                "forms.edit; otherwise submissions.export or forms.edit.";
            summary.Responses[202] = "Rebuild started; poll GET …/rebuilds/current.";
            summary.Responses[403] = "Forbidden. replace or force requires forms.edit.";
            summary.Responses[404] = "Form or active definition not found.";
            summary.Responses[409] = "A rebuild is already in progress (errorCode rebuild_in_progress, rebuildId), or a " +
                "published reporting alias would change meaning and the previous schema was retained.";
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
        StartRebuildRequest request,
        CancellationToken ct)
    {
        if (request.Replace || request.Force)
        {
            var access = await authorizationService.ValidateAccessAsync(Actions.Forms.Edit, ct);
            if (!access.IsSuccess)
            {
                return access.ToProblem();
            }
        }

        return Answer(await mediator.Send(ToCommand(request), ct));
    }

    private Results<Accepted<RebuildView>, ProblemHttpResult> Answer(Result<RebuildStarted> result) =>
        result switch
        {
            { IsSuccess: true } => TypedResults.Accepted(default(string), result.Value.View),
            // A rebuild in progress is named; any other conflict is a published alias, and the replace rolled back.
            { Status: ResultStatus.Conflict, Existing: null } =>
                TypedResults.Problem(AliasConflictProblem.Create(result.Errors.Single(), HttpContext)),
            _ => result.ToProblem(),
        };

    private StartRebuildCommand ToCommand(StartRebuildRequest request) =>
        new(
            tenantContext.TenantId,
            request.FormId,
            request.Replace,
            request.Force,
            request.Scopes is { Count: > 0 } scopes ? scopes : ReportingRebuildScopes.All,
            long.TryParse(userContext.GetCurrentUserId(), out var userId) ? userId : null);
}

/// <summary>Validator for starting a reporting rebuild.</summary>
public sealed class StartRebuildValidator : Validator<StartRebuildRequest>
{
    /// <summary>Builds the rules.</summary>
    public StartRebuildValidator()
    {
        RuleFor(request => request.FormId).GreaterThan(0);
        RuleFor(request => request.Scopes)
            .Must(scopes => scopes is null || ReportingRebuildScopes.AreValid(scopes))
            .WithMessage("scopes must hold completed and/or incomplete, once each.");
    }
}

/// <summary>Request to start a reporting rebuild.</summary>
public sealed class StartRebuildRequest
{
    /// <summary>The form.</summary>
    public long FormId { get; init; }

    /// <summary>Replace the schema and delete the form's rows first (Full recompile). Implies force.</summary>
    public bool Replace { get; init; }

    /// <summary>Flatten every submission again, prepared or not.</summary>
    public bool Force { get; init; }

    /// <summary><c>completed</c>, <c>incomplete</c>, or both in that order (the default).</summary>
    public List<string>? Scopes { get; init; }
}
