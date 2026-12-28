using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>The form, when it was published at least once; see <see cref="Form.IsPublishedRule"/>.</summary>
internal sealed class PublishedFormSpec : Specification<Form>
{
    public PublishedFormSpec(long formId) => Query.Where(form => form.Id == formId).Where(Form.IsPublishedRule);
}
