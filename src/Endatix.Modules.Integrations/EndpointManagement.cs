using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Integrations.Contracts;
using Endatix.Modules.Integrations.Persistence;

namespace Endatix.Modules.Integrations;

internal sealed record EndpointInput(string? Name, string Url, string[] Events, Dictionary<string, string>? CustomHeaders);
internal sealed record EndpointAddress(long? FormId, long Id, long Version);

internal sealed class EndpointManagement(EndpointWrites writes, EndpointAccess access, EndpointEdits edits)
{
    public async Task<Result<EndpointSecretReceipt>> CreateAsync(long? formId, EndpointInput input, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(formId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<EndpointSecretReceipt>();
        }
        var endpoint = new WebHookEndpoint(caller.Value.TenantId, formId, input.Url);
        var issued = edits.Initialize(endpoint, input, caller.Value.LocalUserId);
        if (!issued.IsSuccess)
        {
            return issued.ToErrorResult<EndpointSecretReceipt>();
        }
        await writes.AddAsync(endpoint, ct);
        return Result<EndpointSecretReceipt>.Created(edits.Receipt(endpoint, issued.Value));
    }

    public Task<Result<EndpointDetails>> EditAsync(EndpointAddress address, EndpointInput input, CancellationToken ct) =>
        ChangeAsync(address, (e, rows) => edits.Edit(e, input, rows), ct);

    public Task<Result<EndpointDetails>> SetEnabledAsync(EndpointAddress address, bool enabled, CancellationToken ct) =>
        ChangeAsync(address, (e, rows) => edits.SetEnabled(e, enabled, rows), ct);

    public Task<Result<EndpointDetails>> DeleteAsync(EndpointAddress address, CancellationToken ct) =>
        ChangeAsync(address, edits.Delete, ct);

    public Task<Result<EndpointSecretReceipt>> RotateAsync(EndpointAddress address, CancellationToken ct) =>
        ChangeAsync(address, (e, _) => edits.Rotate(e), ct);

    private async Task<Result<T>> ChangeAsync<T>(EndpointAddress address, Func<WebHookEndpoint, bool, Result<T>> change, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(address.FormId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<T>();
        }
        var owner = new EndpointOwner(caller.Value.TenantId, address.FormId);
        return await writes.ChangeAsync(new(owner, address.Id, address.Version), change, ct);
    }
}
