using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed record OwnedEndpointAddress(EndpointOwner Owner, long Id, long Version);

internal sealed class EndpointWrites(IntegrationsDbContext db, EndpointOwnerLock ownerLock)
{
    public async Task AddAsync(WebHookEndpoint endpoint, CancellationToken ct)
    {
        await using var transaction = await ownerLock.BeginAsync(db, new(endpoint.TenantId, endpoint.FormId), ct);
        db.Endpoints.Add(endpoint);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<Result<T>> ChangeAsync<T>(OwnedEndpointAddress address, Func<WebHookEndpoint, Result<T>> change, CancellationToken ct)
    {
        try
        {
            return await ChangeUnderLockAsync(address, change, ct);
        }
        catch (TransactionLockTimeoutException)
        {
            return Result.Unavailable("Webhook settings are being updated. Retry the request.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Conflict("The webhook endpoint has changed.");
        }
    }

    private async Task<Result<T>> ChangeUnderLockAsync<T>(OwnedEndpointAddress address, Func<WebHookEndpoint, Result<T>> change, CancellationToken ct)
    {
        await using var transaction = await ownerLock.BeginAsync(db, address.Owner, ct);
        var result = await ApplyAsync(address, change, ct);
        if (result.IsSuccess)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return result;
    }

    private async Task<Result<T>> ApplyAsync<T>(OwnedEndpointAddress address, Func<WebHookEndpoint, Result<T>> change, CancellationToken ct)
    {
        var row = await db.Endpoints.AsTracking().SingleOrDefaultAsync(e => e.Id == address.Id
            && e.TenantId == address.Owner.TenantId && e.FormId == address.Owner.FormId, ct);
        if (row is null)
        {
            return Result.NotFound("Webhook endpoint not found.");
        }
        return row.Version == address.Version ? change(row) : Result.Conflict("The webhook endpoint has changed.");
    }
}
