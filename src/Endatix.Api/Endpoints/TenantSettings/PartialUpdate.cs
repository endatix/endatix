using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using Endatix.Infrastructure.Caching;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.TenantSettings;

/// <summary>
/// Endpoint for partially updating tenant settings.
/// </summary>
public sealed class PartialUpdate(IMediator mediator, IPublicTenantCacheInvalidator publicTenantCache)
    : Endpoint<PartialUpdateTenantSettingsRequest, Results<Ok<TenantSettingsModel>, ProblemHttpResult>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        Patch("tenant-settings");
        Permissions(Actions.Tenant.ManageSettings);
        Summary(s =>
        {
            s.Summary = "Partially update tenant settings";
            s.Description = "Updates selected tenant configuration for the current tenant, including its display name. Omitted fields are left unchanged, and the short URL cannot be changed.";
            s.Responses[200] = "Tenant settings updated successfully.";
            s.Responses[400] = "Invalid input data.";
            s.Responses[404] = "Tenant settings not found.";
        });
        Description(builder => builder
            .Produces<TenantSettingsModel>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<TenantSettingsModel>, ProblemHttpResult>> ExecuteAsync(
        PartialUpdateTenantSettingsRequest request,
        CancellationToken ct)
    {
        var updateSettingsResult = await mediator.Send(ToCommand(request), ct);
        if (request.Name is not null && updateSettingsResult.IsSuccess)
        {
            await publicTenantCache.InvalidateCurrentTenantAsync(ct);
        }

        return TypedResultsBuilder
            .MapResult(updateSettingsResult, TenantSettingsMapper.Map)
            .SetTypedResults<Ok<TenantSettingsModel>, ProblemHttpResult>();
    }

    private static PartialUpdateTenantSettingsCommand ToCommand(PartialUpdateTenantSettingsRequest request) => new()
    {
        Name = request.Name,
        RequireFolderAssignment = request.RequireFolderAssignment,
        SubmissionTokenExpiryHours = request.SubmissionTokenExpiryHours,
        ClearSubmissionTokenExpiryHours = request.ClearSubmissionTokenExpiryHours,
    };
}

/// <summary>
/// Request for partially updating tenant settings.
/// </summary>
public sealed class PartialUpdateTenantSettingsRequest
{
    /// <summary>
    /// When set, the organization's new display name. Spaces around it are removed. Control and invisible
    /// characters are refused.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// When set, updates whether forms and templates must be assigned to a folder.
    /// </summary>
    public bool? RequireFolderAssignment { get; set; }

    /// <summary>
    /// When set, updates the default submission session token TTL in hours.
    /// Ignored when <see cref="ClearSubmissionTokenExpiryHours"/> is true.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; set; }

    /// <summary>
    /// When true, clears the tenant session TTL so tokens never expire.
    /// </summary>
    public bool ClearSubmissionTokenExpiryHours { get; set; }
}

/// <summary>
/// Validator for <c>PartialUpdateTenantSettingsRequest</c>.
/// </summary>
public sealed class PartialUpdateTenantSettingsValidator : Validator<PartialUpdateTenantSettingsRequest>
{
    /// <summary>
    /// Default constructor
    /// </summary>
    public PartialUpdateTenantSettingsValidator()
    {
        RuleFor(x => x)
            .Must(HasAnyField)
            .WithMessage(
                "At least one of Name, RequireFolderAssignment, SubmissionTokenExpiryHours, or ClearSubmissionTokenExpiryHours must be provided.");

        this.RuleForTenantName(x => x.Name)
            .When(x => x.Name is not null);

        RuleFor(x => x.SubmissionTokenExpiryHours)
            .GreaterThan(0)
            .When(x => x.SubmissionTokenExpiryHours.HasValue && !x.ClearSubmissionTokenExpiryHours)
            .WithMessage("SubmissionTokenExpiryHours must be greater than 0.");

        RuleFor(x => x.ClearSubmissionTokenExpiryHours)
            .Must((request, clear) => !clear || !request.SubmissionTokenExpiryHours.HasValue)
            .WithMessage("ClearSubmissionTokenExpiryHours cannot be combined with SubmissionTokenExpiryHours.");
    }

    private static bool HasAnyField(PartialUpdateTenantSettingsRequest request) =>
        request.Name is not null
        || request.RequireFolderAssignment.HasValue
        || request.ClearSubmissionTokenExpiryHours
        || request.SubmissionTokenExpiryHours.HasValue;
}
