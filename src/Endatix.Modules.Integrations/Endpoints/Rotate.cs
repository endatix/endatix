using Endatix.Api.Infrastructure;
using Endatix.Modules.Integrations.Contracts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Integrations.Endpoints;

internal abstract class RotateEndpoint(EndpointManagement management)
    : EndpointRoute<EmptyRequest, Results<Ok<EndpointSecretReceipt>, ProblemHttpResult>>
{
    public override void Configure()
    {
        Post(Collection + "/{id:long}/rotate");
        Permissions(Permission);
        Summary(s => s.Summary = "Rotate webhook endpoint");
        Description(b => b.Produces<EndpointSecretReceipt>(200).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503));
    }

    public override async Task<Results<Ok<EndpointSecretReceipt>, ProblemHttpResult>> ExecuteAsync(EmptyRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        return TypedResultsBuilder.FromResult(await management.RotateAsync(Address(), ct));
    }
}

internal sealed class RotateTenantEndpoint(EndpointManagement management) : RotateEndpoint(management)
{
    protected override bool IsFormRoute => false;
}

internal sealed class RotateFormEndpoint(EndpointManagement management) : RotateEndpoint(management)
{
    protected override bool IsFormRoute => true;
}
