using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Forms;
using Endatix.Core.UseCases.Forms.List;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Endpoint for listing forms.
/// </summary>
public class List(IMediator mediator)
    : Endpoint<FormsListRequest, Results<Ok<Paged<FormReadModel>>, ProblemHttpResult>>
{
    private static readonly FormReadModel _exampleForm = new()
    {
        Id = "1",
        Name = "Customer satisfaction",
        IsEnabled = true,
        IsPublic = false,
        SubmissionsCount = 4,
        ActiveNumber = 2,
        PublishedAt = new DateTime(2026, 1, 15, 9, 30, 0, DateTimeKind.Utc),
        PublishedBy = "1",
        HasUnpublishedChanges = true,
        DraftModifiedAt = new DateTime(2026, 1, 20, 14, 5, 0, DateTimeKind.Utc),
    };

    /// <inheritdoc/>
    public override void Configure()
    {
        Get("forms");
        Permissions(Actions.Forms.View);
        Summary(s =>
        {
            s.Summary = "List forms";
            s.Description =
                "Lists tenant forms with paging, search, optional enabled/public/published filters, filter expressions, " +
                "sort, created/modified date bounds, and optional folder scope. The modified date bounds and the sort by " +
                "modified date use the form's own modifiedAt, which an edit of the draft does not change.";
            s.ExampleRequest = new FormsListRequest
            {
                Page = 1,
                PageSize = 20,
                Search = "customer",
                IsEnabled = true,
                IsPublic = false,
                IsPublished = true,
                FolderId = 1,
                Filter = ["name:contains:survey"],
                SortBy = FormListSortBy.Name,
                SortDir = SortDirection.Asc,
            };
            s.ResponseExamples[200] = new Paged<FormReadModel>(
                page: 1,
                pageSize: 20,
                totalRecords: 1,
                totalPages: 1,
                items: [_exampleForm]);
            s.Responses[200] = "Forms retrieved successfully.";
            s.Responses[400] = "Invalid input data.";
        });
        Description(builder => builder
            .Produces<Paged<FormReadModel>>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<Paged<FormReadModel>>, ProblemHttpResult>> ExecuteAsync(
        FormsListRequest request,
        CancellationToken ct)
    {
        var sort = request.ToSortRequest(FormListSortBy.CreatedAt, SortDirection.Desc);
        var result = await mediator.Send(
            new ListFormsQuery(
                request.Page,
                request.PageSize,
                request.Search,
                request.IsEnabled,
                request.IsPublic,
                request.Filter,
                request.FolderId,
                sort.Field,
                sort.IsDescending,
                request.ToCreatedRange(),
                request.ToModifiedRange(),
                request.IsPublished),
            ct);

        return TypedResultsBuilder
            .MapResult(result, Map)
            .SetTypedResults<Ok<Paged<FormReadModel>>, ProblemHttpResult>();
    }

    private static Paged<FormReadModel> Map(Paged<FormDto> pagedForms)
    {
        var items = pagedForms.Items.Select(form => form.ToFormReadModel(includeWebHookSettings: false)).ToList();
        return new Paged<FormReadModel>(
            pagedForms.Page,
            pagedForms.PageSize,
            pagedForms.TotalRecords,
            pagedForms.TotalPages,
            items);
    }
}

/// <summary>
/// Validation rules for the <c>FormsListRequest</c> class.
/// </summary>
public sealed class FormsListValidator : Validator<FormsListRequest>
{
    private static readonly Dictionary<string, Type> _filterableFields = new()
    {
        { "id", typeof(long) },
        { "isEnabled", typeof(bool) },
        { "isPublic", typeof(bool) },
        { "themeId", typeof(long) },
        { "activeDefinitionId", typeof(long) },
        { "folderId", typeof(long?) },
        { "name", typeof(string) },
        { "description", typeof(string) },
    };

    /// <summary>
    /// Default constructor.
    /// </summary>
    public FormsListValidator()
    {
        Include(new SearchablePagedRequestValidator());
        Include(new FilteredRequestValidator(_filterableFields));
        Include(new SortableRequestValidator<FormListSortBy>());
        Include(new CreatedRangeValidator());
        Include(new ModifiedRangeValidator());
    }
}

/// <summary>
/// Request model for listing forms.
/// </summary>
public sealed class FormsListRequest :
    ISearchablePagedRequest,
    IFilterable,
    ISortableRequest<FormListSortBy>,
    ICreatedRange,
    IModifiedRange
{
    /// <inheritdoc />
    public int? Page { get; set; }

    /// <inheritdoc />
    public int? PageSize { get; set; }

    /// <inheritdoc />
    public string? Search { get; set; }

    /// <summary>
    /// When set, filters forms by enabled state.
    /// </summary>
    public bool? IsEnabled { get; set; }

    /// <summary>
    /// When set, filters forms by public visibility.
    /// </summary>
    public bool? IsPublic { get; set; }

    /// <summary>
    /// When true, only forms that were published at least once, also when they are closed. When false, only forms that
    /// were never published.
    /// </summary>
    public bool? IsPublished { get; set; }

    /// <summary>
    /// Optional filter expressions (facets only; not calendar dates).
    /// </summary>
    public IEnumerable<string>? Filter { get; set; }

    /// <summary>
    /// Optional folder id to filter forms.
    /// </summary>
    public long? FolderId { get; set; }

    /// <inheritdoc />
    public FormListSortBy? SortBy { get; set; }

    /// <inheritdoc />
    public SortDirection? SortDir { get; set; }

    /// <inheritdoc />
    public string? CreatedFrom { get; set; }

    /// <inheritdoc />
    public string? CreatedTo { get; set; }

    /// <inheritdoc />
    public string? ModifiedFrom { get; set; }

    /// <inheritdoc />
    public string? ModifiedTo { get; set; }
}
