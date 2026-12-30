using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Specifications.Common;

namespace Endatix.Core.Specifications;

/// <summary>The form, when its live version was never published: <see cref="FormDefinition.IsNeverPublished"/>.</summary>
internal sealed class NeverPublishedFormByIdSpec : Specification<Form>
{
    public NeverPublishedFormByIdSpec(long formId) => Query
        .Where(form => form.Id == formId && form.ActiveDefinition != null)
        .Where(FormDefinition.IsNeverPublished.Of((Form form) => form.ActiveDefinition!));
}
