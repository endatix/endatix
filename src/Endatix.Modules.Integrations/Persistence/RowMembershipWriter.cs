using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class RowMembershipWriter(LegacyOwnerTransaction transaction, LegacyOwnerEdit editor) : IWebHookMembershipWriter
{
    public Task<bool> UsesRowsAsync(CancellationToken ct) => transaction.UsesRowsAsync(ct);
    public Task<Result<SubscriptionReceipt>> ChangeAsync(WebHookOwnerAddress address, WebHookSubscription change, CancellationToken ct)
    {
        var owner = new EndpointOwner(address.TenantId, address.FormId);
        return transaction.RunAsync(owner, async () =>
        {
            var current = await editor.ReadOwnerAsync(owner, ct);
            if (current is null || !address.Condition.Matches(current.WebHookVersion) || current is Form { WebHookSettingsJson: null })
            {
                return LegacyProjectionChange.Conflict().ToErrorResult<SubscriptionReceipt>();
            }
            var result = await ApplyAsync(current, change, ct);
            return result.Map(changed => new SubscriptionReceipt(address.FormId.HasValue ? "form" : "tenant", change.DestinationKey, changed)
            { WebHookVersion = current.WebHookVersion });
        }, ct);
    }

    private async Task<Result<bool>> ApplyAsync(IWebHookOwner owner, WebHookSubscription change, CancellationToken ct)
    {
        var snapshot = WebHookSubscription.ReadSettings(owner);
        if (!snapshot.IsSuccess)
        {
            return snapshot.ToErrorResult<bool>();
        }
        var changed = change.EditProjection(snapshot.Value);
        if (!changed.IsSuccess || !changed.Value)
        {
            return changed;
        }
        // The client selected exactly one membership. The lock and the checked caller
        // precondition bind that operation without treating it as a whole-document replacement.
        var address = new EndpointOwner(owner.TenantId, (owner as Form)?.Id);
        var result = await editor.ApplyLockedAsync(new(address, owner.WebHookVersion, snapshot.Value), ct);
        return result.IsSuccess ? changed : result.ToErrorResult<bool>();
    }
}
