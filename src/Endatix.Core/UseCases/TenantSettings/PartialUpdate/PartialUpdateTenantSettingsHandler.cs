using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.TenantSettings.Get;
using MediatR;
using Entities = Endatix.Core.Entities;

namespace Endatix.Core.UseCases.TenantSettings.PartialUpdate;

/// <summary>
/// Handler for partially updating tenant settings.
/// </summary>
public sealed class PartialUpdateTenantSettingsHandler(
    IRepository<Entities.TenantSettings> repository,
    ITenantContext tenantContext,
    IMediator mediator)
    : ICommandHandler<PartialUpdateTenantSettingsCommand, Result<TenantSettingsDto>>
{
    /// <inheritdoc/>
    public async Task<Result<TenantSettingsDto>> Handle(
        PartialUpdateTenantSettingsCommand request,
        CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId <= 0)
        {
            return Result.Forbidden();
        }

        var spec = TenantSettingsByTenantIdSpec.ForUpdate(tenantContext.TenantId);
        var entity = await repository.FirstOrDefaultAsync(spec, cancellationToken);
        if (entity is null)
        {
            return Result.NotFound("Tenant settings not found.");
        }

        if (request.ExpiryError() is { } error)
        {
            return Result.Invalid(new ValidationError(error));
        }

        if (request.HasUpdates)
        {
            ApplySettings(entity, request);
            await repository.SaveChangesAsync(cancellationToken);
        }

        return await mediator.Send(new GetTenantSettingsQuery(), cancellationToken);
    }

    private static void ApplySettings(Entities.TenantSettings entity, PartialUpdateTenantSettingsCommand request)
    {
        if (request.ReadWebHookSettings() is { } settings)
        {
            entity.UpdateWebHookSettings(settings);
        }

        if (request.RequireFolderAssignment.HasValue)
        {
            entity.UpdateRequireFolderAssignment(request.RequireFolderAssignment.Value);
        }

        if (request.ClearSubmissionTokenExpiryHours || request.SubmissionTokenExpiryHours.HasValue)
        {
            entity.UpdateSubmissionTokenExpiry(request.ClearSubmissionTokenExpiryHours ? null : request.SubmissionTokenExpiryHours);
        }
    }
}
