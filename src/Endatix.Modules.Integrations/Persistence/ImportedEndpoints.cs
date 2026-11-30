using System.Text.Json;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class ImportedEndpoints(ISecretProtector secrets, TimeProvider clock)
{
    private readonly EndpointHeaders _headers = new(secrets);

    public void Update(WebHookEndpoint row, LegacyEndpointSettings entry)
    {
        var headersMatch = _headers.Matches(row.TenantId, row.CustomHeadersCiphertext, entry.Headers);
        if (headersMatch && row.IsEnabled == entry.IsEnabled && row.EventTypesJson == JsonSerializer.Serialize(entry.Events))
        {
            return;
        }

        var encrypted = headersMatch ? row.CustomHeadersCiphertext : _headers.Protect(row.TenantId, entry.Headers);
        var now = clock.GetUtcNow();
        row.Configure(row.Name, entry.Events, encrypted);
        SetEnabled(row, entry.IsEnabled, now);
        row.Modified(now);
    }

    public void Remove(WebHookEndpoint endpoint)
    {
        var now = clock.GetUtcNow();
        endpoint.Delete(now);
        endpoint.Modified(now);
    }

    private static void SetEnabled(WebHookEndpoint row, bool enabled, DateTimeOffset now)
    {
        if (row.IsEnabled == enabled)
        {
            return;
        }
        if (enabled)
        {
            row.Enable();
        }
        else
        {
            row.Disable(now, "manual");
        }
    }
    public WebHookEndpoint Create(EndpointOwner owner, ImportedDestination destination)
    {
        var entry = destination.Settings;
        var endpoint = new WebHookEndpoint(owner.TenantId, owner.FormId, entry.Url);
        var now = clock.GetUtcNow();
        endpoint.Initialize(null, now);
        endpoint.MarkMigrated(destination.Generation);
        endpoint.Configure(null, entry.Events, _headers.Protect(owner.TenantId, entry.Headers));
        endpoint.IssueSecret(secrets, now);
        if (!entry.IsEnabled)
        {
            endpoint.Disable(now, "manual");
        }
        return endpoint;
    }
}
