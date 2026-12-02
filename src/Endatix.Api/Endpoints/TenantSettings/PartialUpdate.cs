using System.Text.Json.Serialization;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Common;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.TenantSettings;

/// <summary>
/// Endpoint for partially updating tenant settings.
/// </summary>
public sealed class PartialUpdate(IMediator mediator)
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
            s.Description = "Updates selected settings. Supply webHookSettings to replace all tenant webhook subscriptions. Stored authentication is write-only.";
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
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        var command = request.ToCommand(AddressPolicy);
        if (!command.IsSuccess)
        {
            return command.ToProblem();
        }

        var edit = await HttpContext.EditAsync(request.WebHookSettings is not null, request.WebHookDocument());
        var updateSettingsResult = await mediator.Send(command.Value with { WebHookEdit = edit }, ct);
        if (updateSettingsResult.IsSuccess)
        { HttpContext.SetWebHookTag(updateSettingsResult.Value.WebHookVersion); }

        return TypedResultsBuilder
            .MapResult(updateSettingsResult, TenantSettingsMapper.Map)
            .SetTypedResults<Ok<TenantSettingsModel>, ProblemHttpResult>();
    }

    /// <summary>The host's save-time policy, injected by FastEndpoints; public-only outside a configured host.</summary>
    public OutboundAddressPolicy AddressPolicy { get; set; } = OutboundAddressPolicy.PublicOnly;
}

/// <summary>
/// Request for partially updating tenant settings.
/// </summary>
public sealed class PartialUpdateTenantSettingsRequest
{
    internal string? WebHookDocument() => WebHookSettings is null ? null : System.Text.Json.JsonSerializer.Serialize(WebHookSettings);

    internal Result<PartialUpdateTenantSettingsCommand> ToCommand(OutboundAddressPolicy policy)
    {
        var command = new PartialUpdateTenantSettingsCommand
        {
            RequireFolderAssignment = RequireFolderAssignment,
            SubmissionTokenExpiryHours = SubmissionTokenExpiryHours,
            ClearSubmissionTokenExpiryHours = ClearSubmissionTokenExpiryHours
        };
        if (UpdatesReviewMode)
        {
            command = command.WithDraftReviewMode(DraftReviewMode);
        }
        return WebHookSettings is null ? command : command.WithWebHookSettings(WebHookSettings, policy);
    }

    internal bool UpdatesReviewMode { get; private set; }

    /// <summary>Omit to preserve; pass null to restore the default or read-only to disable reviewed writes.</summary>
    public string? DraftReviewMode
    {
        get;
        set
        {
            UpdatesReviewMode = true;
            field = value;
        }
    }

    /// <summary>The whole tenant webhook configuration. Omit to preserve it; an empty events map clears it.</summary>
    [JsonConverter(typeof(WebHookReplacementConverter))]
    public WebHookConfiguration? WebHookSettings { get; set; }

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
        _ = RuleFor(x => x).Must(HasUpdate)
            .WithMessage(
                "Provide at least one tenant setting to update.");

        _ = RuleFor(x => x.DraftReviewMode).Must(mode => DraftReviewPolicy.ModeError(mode) is null)
            .WithMessage(x => DraftReviewPolicy.ModeError(x.DraftReviewMode)!);

        _ = RuleFor(x => x.SubmissionTokenExpiryHours)
            .GreaterThan(0)
            .When(x => x.SubmissionTokenExpiryHours.HasValue && !x.ClearSubmissionTokenExpiryHours)
            .WithMessage("SubmissionTokenExpiryHours must be greater than 0.");

        _ = RuleFor(x => x.ClearSubmissionTokenExpiryHours)
            .Must((request, clear) => !clear || !request.SubmissionTokenExpiryHours.HasValue)
            .WithMessage("ClearSubmissionTokenExpiryHours cannot be combined with SubmissionTokenExpiryHours.");
    }

    private static bool HasUpdate(PartialUpdateTenantSettingsRequest request) =>
        request.UpdatesReviewMode || request.RequireFolderAssignment.HasValue || request.WebHookSettings is not null
        || request.ClearSubmissionTokenExpiryHours || request.SubmissionTokenExpiryHours.HasValue;
}
