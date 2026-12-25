using System.Text.Json;
using System.Text.Json.Serialization;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>A queue as the management API describes it: the arguments it was created with, and the policies on top of them.</summary>
internal sealed record QueueSettings(
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("arguments")] Dictionary<string, JsonElement>? Arguments,
    [property: JsonPropertyName("effective_policy_definition")] Dictionary<string, JsonElement>? Policy,
    [property: JsonPropertyName("delivery_limit")] int? DeliveryLimit)
{
    /// <summary>
    /// Every value a setting has. Whether an argument or a policy wins differs per setting, so a caller judges them all.
    /// </summary>
    internal string[] Values(string setting)
    {
        List<string> values = [];
        if (Arguments?.TryGetValue($"x-{setting}", out var argument) == true)
        {
            values.Add(argument.ToString());
        }
        if (Policy?.TryGetValue(setting, out var policy) == true)
        {
            values.Add(policy.ToString());
        }
        return [.. values];
    }
}
