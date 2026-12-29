using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;

namespace Endatix.Core.UseCases.Forms.GetById;

/// <summary>Reads one form and names who published its live version.</summary>
/// <param name="repository">The forms.</param>
/// <param name="tenant">The organization the publisher must belong to.</param>
/// <param name="names">Looks up the publisher's name.</param>
public class GetFormByIdHandler(IFormsRepository repository, ITenantContext tenant, IUserNameReader names) : IQueryHandler<GetFormByIdQuery, Result<FormDto>>
{
    public async Task<Result<FormDto>> Handle(GetFormByIdQuery request, CancellationToken cancellationToken)
    {
        var spec = new FormByIdWithSubmissionsCountSpec(request.FormId);
        var form = await repository.FirstOrDefaultAsync(spec, cancellationToken);
        if (form == null)
        {
            return Result.NotFound("Form not found.");
        }
        return Result.Success(form.PublishedBy is { } publisher
            ? form with { PublishedByName = await names.FindNameAsync(tenant.TenantId, publisher, cancellationToken) }
            : form);
    }
}