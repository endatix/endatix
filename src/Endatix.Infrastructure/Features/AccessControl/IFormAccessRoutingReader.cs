using Endatix.Core.Specifications;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <summary>Reads what routes a public form access check, the same for every caller.</summary>
internal interface IFormAccessRoutingReader
{
    /// <summary>
    /// An enabled form that is not deleted, in any tenant, with its tenant: the caller compares that tenant with its
    /// own. <c>null</c> when there is no such form.
    /// </summary>
    Task<FormProjections.FormAccessRoutingDto?> GetAccessRoutingAsync(long formId, CancellationToken cancellationToken);
}
