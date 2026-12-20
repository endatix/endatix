using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Core.Specifications;

/// <summary>One form with its submission count, live number and draft state.</summary>
public sealed class FormByIdWithSubmissionsCountSpec : SingleResultSpecification<Form, FormDto>, IReadsPublicationStatus
{
    public FormByIdWithSubmissionsCountSpec(long formId)
    {
        Query
            .Where(form => form.Id == formId);

        Query.Select(FormProjections.ToFormDtoWithSubmissionsCount);
    }
}
