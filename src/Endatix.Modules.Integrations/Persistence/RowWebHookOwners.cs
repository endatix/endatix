using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class RowWebHookOwners(LegacyOwnerTransaction transaction, LegacyOwnerEdit editor, LegacyRowChanges rows) : IRowWebHookOwners
{
    public Task<bool> UsesRowsAsync(CancellationToken ct) => transaction.UsesRowsAsync(ct);

    public Task<Result<T>> WithOwnerAsync<T>(OwnedWebHookSelector address, Func<IWebHookOwner, Task<Result<T>>> action, CancellationToken ct)
    {
        var owner = new EndpointOwner(address.TenantId, address.Destination.FormId);
        return transaction.RunAsync<T>(owner, async () =>
        {
            var live = await rows.ForOwnerAsync(owner, ct);
            var matches = live.Where(row => WebHookDestinations.Key(row.Url) == address.Destination.DestinationKey).ToArray();
            if (matches.Length > 1)
            { return LegacyProjectionChange.Conflict(); }
            var current = await editor.ReadOwnerAsync(owner, ct);
            if (matches.Length == 0 || current is null)
            { return Result.NotFound("Webhook destination not found on this owner."); }
            var entry = current.WebHookSigning.Require(address.Destination.DestinationKey, current.WebHookVersion);
            return matches[0].LegacyGeneration is { } original && original != entry.Generation
                ? LegacyProjectionChange.Conflict() : await action(current);
        }, ct);
    }
}
