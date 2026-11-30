using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

public sealed class ActiveFormDefinitionByFormIdSpec : Specification<Form>, ISingleResultSpecification<Form>
{
    public ActiveFormDefinitionByFormIdSpec(long formId)
    {
        Query.Where(f => f.Id == formId)
            .Include(f => f.ActiveDefinition)
            .Include(f => f.Theme);
    }

    /// <summary>Read the form for the tenant named by a worker, even outside a request scope.</summary>
    public ActiveFormDefinitionByFormIdSpec(long formId, long tenantId) : this(formId) =>
        Query.Where(f => f.TenantId == tenantId);
}
