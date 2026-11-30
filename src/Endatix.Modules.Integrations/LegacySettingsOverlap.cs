using System.Text.Json;

namespace Endatix.Modules.Integrations;

// Management uses this policy while delivery still reads legacy settings.
internal static class LegacySettingsOverlap
{
    public const string CONFLICT = "This destination is managed through the existing webhook settings during the upgrade.";

    public static bool OwnsConfiguration(WebHookEndpoint row) => row.Source == "migrated";

    public static bool AllowsEdit(WebHookEndpoint row, EndpointInput input, EndpointHeaders headers)
    {
        if (input.Events is null || !string.Equals(row.Url, input.Url, StringComparison.Ordinal))
        {
            return false;
        }

        var events = input.Events.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (JsonSerializer.Serialize(events) != row.EventTypesJson)
        {
            return false;
        }

        return input.CustomHeaders is null || headers.Matches(row.TenantId, row.CustomHeadersCiphertext,
            events.ToDictionary(name => name, _ => input.CustomHeaders, StringComparer.Ordinal));
    }
}
