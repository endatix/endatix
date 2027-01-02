using System.Net;
using Endatix.Framework.Configuration;
using Endatix.Framework.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Hosting.Options;

/// <summary>
/// With a list of proxies set, warns when an address that is not on it sends <c>X-Forwarded-For</c>, which is what a
/// proxy left off the list does. Changes nothing in the request.
/// </summary>
/// <remarks>
/// Must be the first startup filter, ahead of the one <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c> adds: forwarding
/// replaces the connection's address with the forwarded one.
/// </remarks>
internal sealed partial class UnlistedProxyWarningStartupFilter(
    IOptions<HostingOptions> hostingOptions,
    ILogger<UnlistedProxyWarningStartupFilter> logger,
    TimeProvider? timeProvider = null) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        if (TrustedProxies.Parse(hostingOptions.Value.ReverseProxy.TrustedProxies) is { IsNone: false } proxies)
        {
            ReportedAddresses reported = new(timeProvider ?? TimeProvider.System);
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.ContainsKey(ForwardedHeadersDefaults.XForwardedForHeaderName)
                    && context.Connection.RemoteIpAddress is { } connection)
                {
                    WarnIfUnlisted(proxies, reported, connection);
                }

                return nextMiddleware(context);
            });
        }

        next(app);
    };

    private void WarnIfUnlisted(TrustedProxies proxies, ReportedAddresses reported, IPAddress connection)
    {
        // The forwarding middleware compares an IPv4-mapped IPv6 address as IPv4.
        var address = connection.IsIPv4MappedToIPv6 ? connection.MapToIPv4() : connection;
        if (!proxies.Trusts(address) && reported.TryAdd(address))
        {
            LogUnlisted(logger, address, TrustedProxies.KEY);
        }
    }

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.TRUSTED_PROXY_UNLISTED,
        Level = LogLevel.Warning,
        Message = "Ignored the forwarded headers from {Address}, which is not listed in {SettingKey}. If it is your proxy, load balancer, ingress or Hub server, add it to the list.")]
    private static partial void LogUnlisted(ILogger logger, IPAddress address, string settingKey);

    /// <summary>
    /// The addresses warned about in the current hour. It is capped, so that requests from many addresses fill neither
    /// the log nor the memory.
    /// </summary>
    private sealed class ReportedAddresses(TimeProvider time)
    {
        private const int LIMIT = 16;

        private static readonly TimeSpan Window = TimeSpan.FromHours(1);

        private readonly HashSet<IPAddress> _addresses = [];
        private readonly Lock _gate = new();
        private long _windowStart = time.GetTimestamp();

        public bool TryAdd(IPAddress address)
        {
            lock (_gate)
            {
                if (time.GetElapsedTime(_windowStart) >= Window)
                {
                    _addresses.Clear();
                    _windowStart = time.GetTimestamp();
                }

                return _addresses.Count < LIMIT && _addresses.Add(address);
            }
        }
    }
}
