using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <summary>
/// Where <see cref="PublicFormAccessPolicy"/> reads a form's routing data and its tenant: through the built-in scope
/// reader, which is also the routing reader. A host's own scope reader is not; the routing data is then read in the
/// ambient tenant, and the form's tenant comes from that scope reader.
/// </summary>
internal sealed class FormAccessRouting(IFormRuntimeScopeReader scopeReader, IRepository<Form> formRepository)
{
    public async Task<FormProjections.FormAccessRoutingDto?> ReadAsync(long formId, CancellationToken cancellationToken)
    {
        if (scopeReader is IFormAccessRoutingReader routingReader)
        {
            return await routingReader.GetAccessRoutingAsync(formId, cancellationToken);
        }

        var routing = await formRepository.FirstOrDefaultAsync(new FormProjections.AccessRoutingDtoSpec(formId), cancellationToken);
        var scope = routing is null ? null : await scopeReader.GetAsync(formId, cancellationToken);
        return scope is null ? null : routing! with { TenantId = scope.TenantId };
    }
}
