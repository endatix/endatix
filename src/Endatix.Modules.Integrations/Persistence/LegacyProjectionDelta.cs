using System.Text.Json;
using Endatix.Core.Entities;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed record LegacyProjectionDelta(string Url, LegacyEndpointSettings? Before, LegacyEndpointSettings? After)
{
    internal static List<LegacyProjectionDelta> Between(WebHookConfiguration before, WebHookConfiguration? after)
    {
        var original = LegacyEndpointSettings.Read(before).ToDictionary(e => e.Url, StringComparer.Ordinal);
        var replacement = LegacyEndpointSettings.Read(after ?? new()).ToDictionary(e => e.Url, StringComparer.Ordinal);
        return original.Keys.Union(replacement.Keys, StringComparer.Ordinal)
            .Select(url => new LegacyProjectionDelta(url, original.GetValueOrDefault(url), replacement.GetValueOrDefault(url)))
            .Where(d => !SameSettings(d.Before, d.After)).ToList();
    }

    private static bool SameSettings(LegacyEndpointSettings? first, LegacyEndpointSettings? second) =>
        first is not null && second is not null && first.IsEnabled == second.IsEnabled
        && first.Events.SequenceEqual(second.Events) && first.Headers.Count == second.Headers.Count
        && first.Headers.All(h => second.Headers.TryGetValue(h.Key, out var fields)
            && fields.Count == h.Value.Count && fields.All(f => h.Value.GetValueOrDefault(f.Key) == f.Value));

    internal bool CanApply(List<WebHookEndpoint> endpoints, EndpointHeaders headers, IReadOnlyDictionary<long, long> versions)
    {
        var matches = endpoints.Where(e => e.Url == Url).ToArray();
        if (Before is null)
        {
            return matches.Length == 0;
        }
        return matches is [var row] && versions.GetValueOrDefault(row.Id) == row.Version
            && row.Source == "migrated" && row.IsEnabled == Before.IsEnabled
            && row.EventTypesJson == JsonSerializer.Serialize(Before.Events)
            && headers.Matches(row.TenantId, row.CustomHeadersCiphertext, Before.Headers);
    }

    internal WebHookEndpoint? Apply(ImportedEndpoints imported, IWebHookOwner owner, List<WebHookEndpoint> live)
    {
        if (After is null)
        {
            imported.Remove(live.Single(e => e.Url == Url));
            return null;
        }
        if (Before is not null)
        {
            imported.Update(live.Single(e => e.Url == Url), After);
            return null;
        }
        var generation = owner.WebHookSigning.Require(WebHookDestinations.Key(Url), owner.WebHookVersion).Generation;
        return imported.Create(new(owner.TenantId, (owner as Form)?.Id), new(After, generation));
    }
}
