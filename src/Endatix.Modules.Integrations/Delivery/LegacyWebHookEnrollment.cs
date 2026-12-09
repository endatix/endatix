using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class LegacyWebHookEnrollment(AppDbContext app, WebHookKeyProtection protection, WebHookEventConfigReader reader)
{
    internal async Task<bool> IsOriginalAsync(WebHookDestination target, CancellationToken ct)
    {
        var effective = await reader.ResolveAsync(target.Lookup, ct);
        return !effective.MissingForm && effective.SelectDestination(target.Key).InactiveOutcome is null
            && effective.Bind(target.Key) == target;
    }

    internal async Task<byte[][]?> ReadAsync(WebHookDestination target, DateTimeOffset now, CancellationToken ct)
    {
        var tenant = target.Lookup.TenantId;
        var owner = await OwnerAsync(tenant, target.OwnerFormId, ct);
        if (owner is null || !owner.WebHookSettings.Events.Values.SelectMany(e => e.WebHookEndpoints)
            .Any(e => !string.IsNullOrEmpty(e?.Url) && WebHookDestinations.Key(e.Url) == target.Key))
        {
            return null;
        }
        var entry = owner.WebHookSigning.Require(target.Key, owner.WebHookVersion);
        var protector = protection.For(tenant, new(target.Key, target.OwnerFormId), target.Generation);
        // A destination that requires signing but has no enrolled key is refused, not retried (I58).
        return entry.Generation != target.Generation || !entry.IsEnrolled ? null :
            entry.KeysAt(now).Select(key => Convert.FromBase64String(protector.Unprotect(key))).ToArray();
    }

    internal async Task<WebHookDestination?> DestinationAsync(WebHookEndpoint endpoint, WebHookEventLookup lookup, CancellationToken ct)
    {
        var key = WebHookDestinations.Key(endpoint.Url);
        if (endpoint.LegacyGeneration is { } imported)
        {
            return new(lookup, endpoint.FormId, key, imported);
        }
        var owner = await OwnerAsync(endpoint.TenantId, endpoint.FormId, ct);
        var entry = owner?.WebHookSigning.Find(key);
        return entry is null ? null : new(lookup, endpoint.FormId, key, entry.Generation);
    }

    private async Task<IWebHookOwner?> OwnerAsync(long tenant, long? form, CancellationToken ct) => form is { } id
        ? await app.Forms.AsNoTracking().SingleOrDefaultAsync(e => e.TenantId == tenant && e.Id == id, ct)
        : await app.TenantSettings.AsNoTracking().SingleOrDefaultAsync(e => e.TenantId == tenant, ct);
}
