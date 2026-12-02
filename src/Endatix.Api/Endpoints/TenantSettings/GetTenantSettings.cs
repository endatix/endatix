using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.TenantSettings.Get;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.TenantSettings;

/// <summary>
/// Endpoint for getting tenant settings for the current authenticated user's tenant.
/// Only callers who manage tenant settings see webhook destinations. Stored authentication is never returned.
/// </summary>
public class GetTenantSettings(IMediator mediator) : EndpointWithoutRequest<Results<Ok<TenantSettingsModel>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Get("tenant-settings");
        Permissions(Actions.Access.Hub);
        Summary(s =>
        {
            s.Summary = "Get tenant settings for the current tenant";
            s.Description = "Returns tenant settings. Only tenant settings managers see webhook destination URLs and keys.";
            s.Responses[200] = "Tenant settings retrieved successfully.";
            s.Responses[400] = "Invalid request or tenant context.";
            s.Responses[404] = "Tenant settings not found.";
        });
        Description(builder => builder
            .Produces<TenantSettingsModel>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<TenantSettingsModel>, ProblemHttpResult>> ExecuteAsync(CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        var result = await mediator.Send(new GetTenantSettingsQuery(), ct);
        if (result.IsSuccess)
        {
            HttpContext.SetWebHookTag(result.Value.WebHookVersion);
        }

        return TypedResultsBuilder
            .MapResult(result, TenantSettingsMapper.Map)
            .SetTypedResults<Ok<TenantSettingsModel>, ProblemHttpResult>();
    }
}
