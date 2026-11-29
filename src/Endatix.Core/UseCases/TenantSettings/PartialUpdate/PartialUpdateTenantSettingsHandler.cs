using Endatix.Core.Abstractions;
using Endatix.Core.Common;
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
    IMediator mediator,
    OutboundAddressPolicy addressPolicy)
    : ICommandHandler<PartialUpdateTenantSettingsCommand, Result<TenantSettingsDto>>
{
    /// <summary>Uses the default public-address-only policy outside a configured host.</summary>
    public PartialUpdateTenantSettingsHandler(IRepository<Entities.TenantSettings> repository, ITenantContext tenantContext,
        IMediator mediator) : this(repository, tenantContext, mediator, OutboundAddressPolicy.PublicOnly) { }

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

        if (request.WebHookSettings is { } settings && TenantWebHookSettingsValidation.Error(settings, addressPolicy) is { } error)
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
        if (request.WebHookSettings is { } settings)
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
