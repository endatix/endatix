using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>The part of the management API's overview that tells the broker's version.</summary>
internal sealed record BrokerOverview([property: JsonPropertyName("rabbitmq_version")] string? Version);

/// <summary>Decides whether a broker version can run the consumers safely.</summary>
internal static partial class BrokerVersion
{
    /// <summary>
    /// The first version that takes a consumer timeout for each consumer. An older broker ignores it, and would then take a
    /// message back at its own timeout while the handler still runs, without counting that towards the delivery limit.
    /// </summary>
    internal static Version Oldest { get; } = new(4, 3);

    /// <summary>
    /// <see langword="true"/> for <see cref="Oldest"/> or later, whatever follows the minor version, such as a build suffix.
    /// A version that cannot be read is refused.
    /// </summary>
    internal static bool IsSupported(string? version)
    {
        var match = MajorAndMinor().Match(version ?? "");
        return match.Success
            && int.TryParse(match.Groups[1].ValueSpan, out var major)
            && int.TryParse(match.Groups[2].ValueSpan, out var minor)
            && new Version(major, minor) >= Oldest;
    }

    [GeneratedRegex(@"^(\d+)\.(\d+)(?:[.+-]|$)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MajorAndMinor();
}
