using Endatix.Core.Abstractions.Authorization;
using FastEndpoints;

namespace Endatix.Modules.Integrations.Endpoints;

internal abstract class EndpointRoute<TRequest, TResponse>(EndpointManagement management) : Endpoint<TRequest, TResponse>
    where TRequest : notnull
{
    protected EndpointManagement Management { get; } = management;
    protected abstract bool IsFormRoute { get; }
    protected string Collection => IsFormRoute ? "forms/{formId:long}/webhook-endpoints" : "tenant-settings/webhook-endpoints";
    protected long? FormId => IsFormRoute ? Route<long>("formId") : null;
    protected string Permission => IsFormRoute ? Actions.Forms.Edit : Actions.Tenant.ManageSettings;

    protected EndpointAddress Address()
    {
        var match = HttpContext.Request.Headers.IfMatch.ToString();
        var version = long.TryParse(match.Trim('"'), out var number) ? number : -1;
        return new(FormId, Route<long>("id"), version);
    }
}
