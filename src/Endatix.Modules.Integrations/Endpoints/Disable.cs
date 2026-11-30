using Endatix.Api.Infrastructure;
using Endatix.Modules.Integrations.Contracts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Integrations.Endpoints;

internal abstract class DisableEndpoint(EndpointManagement management)
    : EndpointRoute<EmptyRequest, Results<Ok<EndpointDetails>, ProblemHttpResult>>
{
    public override void Configure()
    {
        Post(Collection + "/{id:long}/disable");
        Permissions(Permission);
        Summary(s => s.Summary = "Disable webhook endpoint");
        Description(b => b.Produces<EndpointDetails>(200).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503));
    }

    public override async Task<Results<Ok<EndpointDetails>, ProblemHttpResult>> ExecuteAsync(EmptyRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        return TypedResultsBuilder.FromResult(await management.SetEnabledAsync(Address(), false, ct));
    }
}

internal sealed class DisableTenantEndpoint(EndpointManagement management) : DisableEndpoint(management)
{
    protected override bool IsFormRoute => false;
}

internal sealed class DisableFormEndpoint(EndpointManagement management) : DisableEndpoint(management)
{
    protected override bool IsFormRoute => true;
}
