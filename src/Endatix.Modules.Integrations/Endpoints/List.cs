using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Integrations.Contracts;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Integrations.Endpoints;

internal sealed class EndpointListRequest : IPagedRequest
{
    public int? Page { get; set; }
    public int? PageSize { get; set; }
}

internal sealed class EndpointListValidator : Validator<EndpointListRequest>
{
    public EndpointListValidator()
    {
        Include(new PageableRequestValidator());
        RuleFor(r => r.PageSize).LessThanOrEqualTo(PagedRequestLimits.MAX_PAGE_SIZE);
    }
}

internal abstract class ListEndpoint(EndpointManagement management)
    : EndpointRoute<EndpointListRequest, Results<Ok<Paged<EndpointDetails>>, ProblemHttpResult>>(management)
{
    public override void Configure()
    {
        Get(Collection);
        Permissions(Permission);
        Summary(s => s.Summary = "List webhook endpoints");
        Description(b => b.Produces<Paged<EndpointDetails>>(200).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404));
    }

    public override async Task<Results<Ok<Paged<EndpointDetails>>, ProblemHttpResult>> ExecuteAsync(EndpointListRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        return TypedResultsBuilder.FromResult(await Management.ListAsync(FormId, new PageRequest(req.Page, req.PageSize), ct));
    }
}

internal sealed class ListTenantEndpoint(EndpointManagement management) : ListEndpoint(management)
{
    protected override bool IsFormRoute => false;
}

internal sealed class ListFormEndpoint(EndpointManagement management) : ListEndpoint(management)
{
    protected override bool IsFormRoute => true;
}
