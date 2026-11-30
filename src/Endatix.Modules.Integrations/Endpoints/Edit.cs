using Endatix.Api.Infrastructure;
using Endatix.Modules.Integrations.Contracts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Integrations.Endpoints;

internal abstract class EditEndpoint(EndpointManagement management)
    : EndpointRoute<EndpointInput, Results<Ok<EndpointDetails>, ProblemHttpResult>>
{
    public override void Configure()
    {
        Put(Collection + "/{id:long}");
        Permissions(Permission);
        Summary(s => s.Summary = "Edit webhook endpoint");
        Description(b => b.Produces<EndpointDetails>(200).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503));
    }

    public override async Task<Results<Ok<EndpointDetails>, ProblemHttpResult>> ExecuteAsync(EndpointInput req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        return TypedResultsBuilder.FromResult(await management.EditAsync(Address(), req, ct));
    }
}

internal sealed class EditTenantEndpoint(EndpointManagement management) : EditEndpoint(management)
{
    protected override bool IsFormRoute => false;
}

internal sealed class EditFormEndpoint(EndpointManagement management) : EditEndpoint(management)
{
    protected override bool IsFormRoute => true;
}
