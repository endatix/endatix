using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <summary>
/// Where <see cref="PublicFormAccessPolicy"/> reads a form's routing data and its tenant: through the built-in scope
/// reader, which is also the routing reader. A host's own scope reader is not; that scope reader then decides whether
/// the form exists, is open and is public, and gives its tenant. Only a private form's routing data is read in the
/// ambient tenant.
/// </summary>
internal sealed class FormAccessRouting(IFormRuntimeScopeReader scopeReader, IRepository<Form> formRepository)
{
    public async Task<FormProjections.FormAccessRoutingDto?> ReadAsync(long formId, CancellationToken cancellationToken)
    {
        if (scopeReader is IFormAccessRoutingReader routingReader)
        {
            return await routingReader.GetAccessRoutingAsync(formId, cancellationToken);
        }

        var scope = await scopeReader.GetAsync(formId, cancellationToken);
        if (scope is null || !scope.IsEnabled)
        {
            return null;
        }

        // A public form routes without its one-response setting, so it needs no tenant-filtered read.
        if (scope.IsPublic)
        {
            return new FormProjections.FormAccessRoutingDto(IsPublic: true, LimitOnePerUser: false, formId) { TenantId = scope.TenantId };
        }

        var routing = await formRepository.FirstOrDefaultAsync(new FormProjections.AccessRoutingDtoSpec(formId), cancellationToken);
        return routing is null ? null : routing with { IsPublic = false, TenantId = scope.TenantId };
    }
}
