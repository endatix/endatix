using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed record OwnedEndpointAddress(EndpointOwner Owner, long Id, long Version);

internal sealed class EndpointWrites(IntegrationsDbContext db, EndpointOwnerLock ownerLock, NativeOwnerProjection projection)
{
    public async Task AddAsync(WebHookEndpoint endpoint, CancellationToken ct)
    {
        await using var transaction = await ownerLock.BeginAsync(db, new(endpoint.TenantId, endpoint.FormId), ct);
        db.Endpoints.Add(endpoint);
        await db.SaveChangesAsync(ct);
        if (await projection.IsActiveAsync(ct))
        {
            await projection.PublishAsync(endpoint, ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<Result<T>> ChangeAsync<T>(OwnedEndpointAddress address, Func<WebHookEndpoint, bool, Result<T>> change, CancellationToken ct)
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

    private async Task<Result<T>> ChangeUnderLockAsync<T>(OwnedEndpointAddress address, Func<WebHookEndpoint, bool, Result<T>> change, CancellationToken ct)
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

    private async Task<Result<T>> ApplyAsync<T>(OwnedEndpointAddress address, Func<WebHookEndpoint, bool, Result<T>> change, CancellationToken ct)
    {
        var row = await db.Endpoints.AsTracking().SingleOrDefaultAsync(e => e.Id == address.Id
            && e.TenantId == address.Owner.TenantId && e.FormId == address.Owner.FormId, ct);
        if (row is null)
        {
            return Result.NotFound("Webhook endpoint not found.");
        }
        if (row.Version != address.Version)
        {
            return Result.Conflict("The webhook endpoint has changed.");
        }
        return await EditAndProjectAsync(row, change, ct);
    }

    private async Task<Result<T>> EditAndProjectAsync<T>(WebHookEndpoint row, Func<WebHookEndpoint, bool, Result<T>> change, CancellationToken ct)
    {
        var authoritative = await projection.IsActiveAsync(ct);
        var before = row.Projection();
        var result = change(row, authoritative);
        if (result.IsSuccess && authoritative && before != row.Projection())
        {
            if (before.Url != row.Url && await HasReplacementCollisionAsync(row, ct))
            {
                db.Entry(row).State = EntityState.Detached;
                return Result.Conflict("The replacement URL already belongs to another endpoint on this owner.");
            }
            await db.SaveChangesAsync(ct);
            await projection.PublishAsync(row, ct);
        }
        return result;
    }

    private async Task<bool> HasReplacementCollisionAsync(WebHookEndpoint row, CancellationToken ct)
    {
        var matches = await db.Endpoints.Where(e => e.TenantId == row.TenantId && e.FormId == row.FormId && e.Id != row.Id && e.Url == row.Url)
            .Select(e => e.Url).ToListAsync(ct);
        return matches.Contains(row.Url, StringComparer.Ordinal);
    }
}
