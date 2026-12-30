using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>The form, when its live version was never published: <see cref="FormDefinition.IsNeverPublished"/>.</summary>
internal sealed class NeverPublishedFormByIdSpec : Specification<Form>
{
    public NeverPublishedFormByIdSpec(long formId) => Query.Where(form =>
        form.Id == formId && form.ActiveDefinition != null && form.ActiveDefinition.IsDraft &&
        form.ActiveDefinition.Source == Versioning.ContentVersionSources.CREATE);
}
