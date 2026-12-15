using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.UseCases.Forms.GetById;

public class GetFormByIdHandler(IFormsRepository repository) : IQueryHandler<GetFormByIdQuery, Result<FormDto>>
{
    public async Task<Result<FormDto>> Handle(GetFormByIdQuery request, CancellationToken cancellationToken)
    {
        var spec = new FormByIdWithSubmissionsCountSpec(request.FormId);
        var form = await repository.FirstOrDefaultAsync(spec, cancellationToken);
        if (form == null)
        {
            return Result.NotFound("Form not found.");
        }
        // One form can refuse to present an ambiguous live version; a list shows the item with its marker instead.
        return form.PublicationState == FormPublicationStates.NEEDS_RECONCILIATION
            ? DraftErrors.NumberReconciliation<FormDto>(request.FormId)
            : Result.Success(form);
    }
}
