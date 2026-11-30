using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Integrations.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations;

internal sealed record EndpointInput(string? Name, string Url, string[] Events, Dictionary<string, string>? CustomHeaders);
internal sealed record EndpointAddress(long? FormId, long Id, long Version);

internal sealed class EndpointManagement(IntegrationsDbContext db, EndpointAccess access, EndpointEdits edits)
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
        db.Endpoints.Add(endpoint);
        await db.SaveChangesAsync(ct);
        return Result<EndpointSecretReceipt>.Created(edits.Receipt(endpoint, issued.Value));
    }

    public Task<Result<EndpointDetails>> EditAsync(EndpointAddress address, EndpointInput input, CancellationToken ct) =>
        ChangeAsync(address, e => edits.Edit(e, input), ct);

    public Task<Result<EndpointDetails>> SetEnabledAsync(EndpointAddress address, bool enabled, CancellationToken ct) =>
        ChangeAsync(address, e => edits.SetEnabled(e, enabled), ct);

    public Task<Result<EndpointDetails>> DeleteAsync(EndpointAddress address, CancellationToken ct) =>
        ChangeAsync(address, edits.Delete, ct);

    public Task<Result<EndpointSecretReceipt>> RotateAsync(EndpointAddress address, CancellationToken ct) =>
        ChangeAsync(address, edits.Rotate, ct);

    private async Task<Result<T>> ChangeAsync<T>(EndpointAddress address, Func<WebHookEndpoint, Result<T>> change, CancellationToken ct)
    {
        var row = await FindForEditAsync(address, ct);
        if (!row.IsSuccess)
        {
            return row.ToErrorResult<T>();
        }
        var result = change(row.Value);
        return result.IsSuccess ? await SaveAsync(result, ct) : result;
    }

    private async Task<Result<WebHookEndpoint>> FindForEditAsync(EndpointAddress address, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(address.FormId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<WebHookEndpoint>();
        }

        var row = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == address.Id && e.TenantId == caller.Value.TenantId
            && e.FormId == address.FormId, ct);
        if (row is null)
        {
            return Result.NotFound("Webhook endpoint not found.");
        }

        return row.Version == address.Version ? row : Result.Conflict("The webhook endpoint has changed.");
    }

    private async Task<Result<T>> SaveAsync<T>(Result<T> result, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Conflict("The webhook endpoint has changed.");
        }
    }
}
