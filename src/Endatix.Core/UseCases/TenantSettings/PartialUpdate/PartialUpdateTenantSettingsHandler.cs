using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.TenantSettings.Get;
using Endatix.Core.UseCases.Tenants;
using Entities = Endatix.Core.Entities;
using MediatR;

namespace Endatix.Core.UseCases.TenantSettings.PartialUpdate;

/// <summary>
/// Handler for partially updating tenant settings.
/// </summary>
public sealed class PartialUpdateTenantSettingsHandler(
    IRepository<Entities.TenantSettings> repository,
    IRepository<Entities.Tenant> tenantRepository,
    ITenantContext tenantContext,
    IMediator mediator)
    : ICommandHandler<PartialUpdateTenantSettingsCommand, Result<TenantSettingsDto>>
{
    /// <inheritdoc/>
    public async Task<Result<TenantSettingsDto>> Handle(
        PartialUpdateTenantSettingsCommand request,
        CancellationToken cancellationToken)
    {
        var spec = new TenantSettingsByTenantIdSpec(tenantContext.TenantId);
        var entity = await repository.FirstOrDefaultAsync(spec, cancellationToken);
        if (entity is null)
        {
            return Result.NotFound("Tenant settings not found.");
        }

        var changesSettings = ApplySettings(entity, request);
        if (request.Name is not null)
        {
            var renamed = await RenameAsync(request.Name, entity, cancellationToken);
            if (!renamed.IsSuccess)
            {
                return renamed.ToErrorResult<TenantSettingsDto>();
            }
        }

        // The update saves the whole unit of work, so a rename and a settings change are stored together or not at all.
        if (changesSettings)
        {
            await repository.UpdateAsync(entity, cancellationToken);
        }
        else if (request.Name is not null)
        {
            await tenantRepository.SaveChangesAsync(cancellationToken);
        }

        return await mediator.Send(new GetTenantSettingsQuery(), cancellationToken);
    }

    private static bool ApplySettings(Entities.TenantSettings settings, PartialUpdateTenantSettingsCommand request)
    {
        if (request.RequireFolderAssignment.HasValue)
        {
            settings.UpdateRequireFolderAssignment(request.RequireFolderAssignment.Value);
        }

        var changesTokenExpiry = request.ClearSubmissionTokenExpiryHours || request.SubmissionTokenExpiryHours.HasValue;
        if (changesTokenExpiry)
        {
            settings.UpdateSubmissionTokenExpiry(
                request.ClearSubmissionTokenExpiryHours ? null : request.SubmissionTokenExpiryHours);
        }

        return request.RequireFolderAssignment.HasValue || changesTokenExpiry;
    }

    /// <summary>Renames the current tenant as the platform's update does, with the same rule and the same event.</summary>
    private async Task<Result> RenameAsync(string requestedName, Entities.TenantSettings settings, CancellationToken cancellationToken)
    {
        var name = TenantWriteRules.NameToStore(requestedName, nameof(PartialUpdateTenantSettingsCommand.Name));
        if (!name.IsSuccess)
        {
            return Result.Invalid(name.ValidationErrors);
        }

        var tenant = await tenantRepository.SingleOrDefaultAsync(
            new TenantSpecifications.ByIdSpec(tenantContext.TenantId),
            cancellationToken);
        if (tenant is null)
        {
            return Result.NotFound("Tenant not found.");
        }

        tenant.UpdateName(name.Value);
        tenant.RaiseUpdated(settings);
        return Result.Success();
    }
}
