using Endatix.Framework.Configuration;
using Endatix.Framework.Hosting;
using Endatix.Framework.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Hosting.Options;

/// <summary>
/// With <see cref="ReverseProxyOptions.TrustedProxies"/> set, settles the caller's address from the listed proxies
/// before anything else reads it. With it unset, leaves the pipeline alone and says so at startup.
/// </summary>
internal sealed partial class TrustedProxiesStartupFilter(
    IOptions<HostingOptions> hostingOptions,
    IAppEnvironment environment,
    ILogger<TrustedProxiesStartupFilter> logger) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        if (TrustedProxies.Parse(hostingOptions.Value.ReverseProxy.TrustedProxies) is null)
        {
            LogNotListed(logger, environment.IsDevelopment() ? LogLevel.Information : LogLevel.Warning, TrustedProxies.KEY);
        }
        else
        {
            app.UseForwardedHeaders();

            // The forwarded address is settled on the connection by now. Later code reads it from there.
            app.Use((context, nextMiddleware) =>
            {
                context.Request.Headers.Remove(ForwardedHeadersDefaults.XForwardedForHeaderName);
                return nextMiddleware(context);
            });
        }

        next(app);
    };

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.TRUSTED_PROXIES_NOT_LISTED,
        Message = "{SettingKey} is not set. List the addresses or networks of the proxies the API trusts, including the Hub, or set it to none if clients reach the API directly. From 0.10.0 only listed proxies are trusted.")]
    private static partial void LogNotListed(ILogger logger, LogLevel level, string settingKey);
}
