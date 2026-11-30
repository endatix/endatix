using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Specifications.Parameters;

namespace Endatix.Core.UseCases.Submissions.ListByFormId;

/// <summary>Lists submissions. The legacy two-repository constructor recognizes parents through their definitions.</summary>
public class ListByFormIdHandler(
    IRepository<Submission> submissionsRepository,
    IRepository<FormDefinition> formDefinitionsRepository
    ) : IQueryHandler<ListByFormIdQuery, Result<Paged<SubmissionDto>>>
{
    private readonly Func<long, CancellationToken, Task<bool>> _visibleForm =
        (id, ct) => formDefinitionsRepository.AnyAsync(new FormDefinitionsByFormIdSpec(id), ct);

    /// <summary>Reads the parent directly, including a newly created form that only has a draft.</summary>
    public ListByFormIdHandler(IRepository<Submission> submissions, IRepository<FormDefinition> definitions,
        IFormsRepository forms, ITenantContext tenant) : this(submissions, definitions)
    {
        _visibleForm = (id, ct) => tenant.TenantId > 0
            ? forms.AnyAsync(new FormSpecifications.ByIdForTenant(id, tenant.TenantId), ct) : Task.FromResult(false);
    }

    /// <inheritdoc/>
    public async Task<Result<Paged<SubmissionDto>>> Handle(ListByFormIdQuery request, CancellationToken cancellationToken)
    {
        if (!await _visibleForm(request.FormId, cancellationToken))
        {
            return Result.NotFound("Form not found.");
        }

        var pagingParams = new PagingParameters(request.Page, request.PageSize);
        var filterParams = new FilterParameters(request.FilterExpressions ?? Array.Empty<string>());
        var listFilter = new SubmissionsListFilter(
            request.SortBy,
            request.SortDescending,
            request.Created,
            request.Modified,
            request.Started,
            request.Completed);
        var totalCountSpec = new SubmissionsByFormIdCountSpec(request.FormId, filterParams, listFilter);
        var totalCount = await submissionsRepository.CountAsync(totalCountSpec, cancellationToken);
        var resolved = pagingParams.ForTotal(totalCount);

        IReadOnlyList<SubmissionDto> submissions = [];
        if (totalCount > 0)
        {
            var pageSpec = new SubmissionsByFormIdSpec(request.FormId, new PagingParameters(resolved), filterParams, listFilter);
            submissions = [.. await submissionsRepository.ListAsync(pageSpec, cancellationToken)];
        }

        return Result.Success(resolved.ToPaged(submissions));
    }
}
