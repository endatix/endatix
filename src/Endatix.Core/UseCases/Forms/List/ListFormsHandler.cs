using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.Specifications.Parameters;
using Microsoft.Extensions.Logging;

namespace Endatix.Core.UseCases.Forms.List;

/// <summary>
/// Handler for listing forms.
/// </summary>
public sealed class ListFormsHandler(
    IFormsRepository repository,
    ILogger<ListFormsHandler> logger)
    : IQueryHandler<ListFormsQuery, Result<Paged<FormDto>>>
{
    /// <inheritdoc/>
    public async Task<Result<Paged<FormDto>>> Handle(
        ListFormsQuery request,
        CancellationToken cancellationToken)
    {
        try
        {
            var pagingParams = new PagingParameters(request.Page, request.PageSize);
            var filterParams = CreateFilterParameters(request);
            var search = request.Search?.Trim();

            var countSpec = new FormsListFilterSpec(
                filterParams,
                search,
                request.Created,
                request.Modified);
            var totalRecords = await repository.CountAsync(countSpec, cancellationToken);

            var resolved = pagingParams.ForTotal(totalRecords);
            var queryPagingParams = new PagingParameters(resolved);

            var forms = await LoadFormsPageAsync(
                totalRecords,
                queryPagingParams,
                filterParams,
                search,
                request,
                cancellationToken);

            return PageResult(resolved, forms);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to list forms");
            return Result.Error("Failed to list forms.");
        }
    }

    private static Result<Paged<FormDto>> PageResult(ResolvedPage page, List<FormDto> forms) =>
        forms.Exists(form => form.RequiresNumberReconciliation)
            ? Result.Unavailable(Entities.FormPublication.NUMBER_RECONCILIATION_REQUIRED)
            : Result.Success(page.ToPaged(forms));

    private async Task<List<FormDto>> LoadFormsPageAsync(
        int totalRecords,
        PagingParameters pagingParams,
        FilterParameters filterParams,
        string? search,
        ListFormsQuery request,
        CancellationToken cancellationToken)
    {
        if (totalRecords <= 0)
        {
            return [];
        }

        var searchFormSpec = new FormsWithSubmissionsCountSpec(
            pagingParams,
            filterParams,
            search,
            request.SortBy,
            request.SortDescending,
            request.Created,
            request.Modified);

        return await repository.ListAsync(searchFormSpec, cancellationToken);
    }

    private static FilterParameters CreateFilterParameters(ListFormsQuery request)
    {
        var filterList = new List<string>();
        if (request.FilterExpressions is not null)
        {
            filterList.AddRange(request.FilterExpressions);
        }

        if (request.FolderId.HasValue)
        {
            filterList.Add($"FolderId:{request.FolderId.Value}");
        }

        if (request.IsEnabled.HasValue)
        {
            filterList.Add($"isEnabled:{request.IsEnabled.Value.ToString().ToLowerInvariant()}");
        }

        if (request.IsPublic.HasValue)
        {
            filterList.Add($"isPublic:{request.IsPublic.Value.ToString().ToLowerInvariant()}");
        }

        return new FilterParameters(filterList);
    }
}
