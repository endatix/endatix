using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using IPNetwork = System.Net.IPNetwork;

namespace Endatix.Hosting.Options;

/// <summary>
/// The proxies the operator lists in <c>Endatix:Hosting:ReverseProxy:TrustedProxies</c>. No address and no network means
/// the operator set <c>none</c>: no proxy is trusted.
/// </summary>
internal sealed record TrustedProxies(IReadOnlyList<IPAddress> Addresses, IReadOnlyList<IPNetwork> Networks)
{
    internal const string KEY = "Endatix:Hosting:ReverseProxy:TrustedProxies";

    private const string NONE = "none";

    public bool IsNone => Addresses.Count == 0 && Networks.Count == 0;

    public bool Trusts(IPAddress address) =>
        Addresses.Contains(address) || Networks.Any(network => network.Contains(address));

    /// <summary>
    /// Refuses an array with a message that names the setting. Binding would refuse it too, without saying which.
    /// </summary>
    /// <exception cref="InvalidOperationException">The setting is an array.</exception>
    public static void RefuseArray(IConfiguration configuration)
    {
        if (configuration.GetSection(KEY).GetChildren().Any())
        {
            throw Invalid("must be one comma-separated string, not an array.");
        }
    }

    /// <summary>Reads a comma-separated list of IP addresses and CIDR networks, or <c>none</c>.</summary>
    /// <exception cref="InvalidOperationException">An entry is neither.</exception>
    public static TrustedProxies? Parse(string? value)
    {
        var entries = value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (entries.Length == 0)
        {
            return null;
        }

        if (entries.Contains(NONE, StringComparer.OrdinalIgnoreCase))
        {
            return entries.Length == 1
                ? new TrustedProxies([], [])
                : throw Invalid($"\"{NONE}\" must be the only entry.");
        }

        return ReadEntries(entries);
    }

    private static TrustedProxies ReadEntries(string[] entries)
    {
        List<IPAddress> addresses = [];
        List<IPNetwork> networks = [];
        foreach (var entry in entries)
        {
            var slash = entry.IndexOf('/');
            if (slash < 0)
            {
                var address = ReadAddress(entry, entry);
                addresses.Add(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
            }
            else
            {
                networks.Add(ReadNetwork(ReadAddress(entry[..slash], entry), entry[(slash + 1)..], entry));
            }
        }

        return new TrustedProxies(addresses, networks);
    }

    private static IPAddress ReadAddress(string text, string entry)
    {
        var bracketed = text is ['[', .., ']'];
        var bare = bracketed ? text[1..^1] : text;
        if (bare.AsSpan().IndexOfAny("%[]") >= 0 || !IPAddress.TryParse(bare, out var address))
        {
            throw NotAnAddress(entry);
        }

        // IPAddress.TryParse also reads "10" and "010.0.0.1", as addresses the operator did not write.
        if (address.AddressFamily == AddressFamily.InterNetwork && (bracketed || address.ToString() != bare))
        {
            throw NotAnAddress(entry);
        }

        return address;
    }

    private static IPNetwork ReadNetwork(IPAddress address, string prefix, string entry)
    {
        if (address.IsIPv4MappedToIPv6
            || !int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            throw NotAnAddress(entry);
        }

        if (length == 0)
        {
            throw Invalid($"\"{entry}\" trusts every address. List your proxies instead.");
        }

        return IPNetwork.TryParse($"{address}/{length}", out var network) ? network : throw NotAnAddress(entry);
    }

    private static InvalidOperationException NotAnAddress(string entry) =>
        Invalid($"\"{entry}\" is not an IP address or CIDR network.");

    private static InvalidOperationException Invalid(string reason) => new($"{KEY}: {reason}");
}
