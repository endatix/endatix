using System.Diagnostics.CodeAnalysis;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Specifications.Common;

namespace Endatix.Core.Specifications;

/// <summary>
/// The form, when it was published and then closed. Reads any tenant, because visitors have none: the caller decides who
/// may know that the form exists.
/// </summary>
[Experimental("ENDATIX0009")]
public sealed class ClosedFormSpec : Specification<Form>
{
    /// <param name="formId">The form to look for.</param>
    public ClosedFormSpec(long formId) =>
        Query
            .IgnoreQueryFilters()
            .Where(form => form.Id == formId && !form.IsDeleted)
            .Where(Form.IsPublishedRule.Into((Form form, bool isPublished) => !form.IsEnabled && isPublished));
}
