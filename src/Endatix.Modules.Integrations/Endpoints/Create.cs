using Endatix.Api.Infrastructure;
using Endatix.Modules.Integrations.Contracts;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Modules.Integrations.Endpoints;

internal abstract class CreateEndpoint(EndpointManagement management)
    : EndpointRoute<EndpointInput, Results<Created<EndpointSecretReceipt>, ProblemHttpResult>>(management)
{
    public override void Configure()
    {
        Post(Collection);
        Permissions(Permission);
        Summary(s => s.Summary = "Create webhook endpoint");
        Description(b => b.Produces<EndpointSecretReceipt>(201).ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409));
    }

    public override async Task<Results<Created<EndpointSecretReceipt>, ProblemHttpResult>> ExecuteAsync(EndpointInput req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "private, no-store";
        return TypedResultsBuilder.FromResult(await Management.CreateAsync(FormId, req, ct));
    }
}

internal sealed class CreateTenantEndpoint(EndpointManagement management) : CreateEndpoint(management)
{
    protected override bool IsFormRoute => false;
}

internal sealed class CreateFormEndpoint(EndpointManagement management) : CreateEndpoint(management)
{
    protected override bool IsFormRoute => true;
}
