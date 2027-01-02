using Endatix.Framework.Configuration;
using Endatix.Framework.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Endatix.Hosting.Options;

internal static class ReverseProxyServiceCollectionExtensions
{
    internal static IServiceCollection AddEndatixReverseProxy(this IServiceCollection services, IConfiguration configuration)
    {
        TrustedProxies.RefuseArray(configuration);

        services
            .AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<HostingOptions>, IAppEnvironment>((options, hostingOptions, environment) =>
                ApplyHosting(options, hostingOptions.Value.ReverseProxy, environment))
            // PostConfigure runs after every Configure, so the operator's list wins over
            // ASPNETCORE_FORWARDEDHEADERS_ENABLED and over host code that configures these options.
            .PostConfigure<IOptions<HostingOptions>>((options, hostingOptions) =>
                ApplyTrustedProxies(options, hostingOptions.Value.ReverseProxy));

        services.TryAddEnumerable(ServiceDescriptor.Transient<IStartupFilter, TrustedProxiesStartupFilter>());
        AddUnlistedProxyWarning(services);

        return services;
    }

    private static void AddUnlistedProxyWarning(IServiceCollection services)
    {
        if (services.Any(service => service.ImplementationType == typeof(UnlistedProxyWarningStartupFilter)))
        {
            return;
        }

        // Filters run in registration order, and the warning needs the address the connection came from.
        services.Insert(0, ServiceDescriptor.Transient<IStartupFilter, UnlistedProxyWarningStartupFilter>());
    }

    private static void ApplyHosting(
        ForwardedHeadersOptions options,
        ReverseProxyOptions reverseProxy,
        IAppEnvironment environment)
    {
        if (!reverseProxy.Enabled)
        {
            return;
        }

        options.ForwardedHeaders =
            ForwardedHeaders.XForwardedFor |
            ForwardedHeaders.XForwardedHost |
            ForwardedHeaders.XForwardedProto |
            ForwardedHeaders.XForwardedPrefix;

        // Trust-all is intentionally limited to Development. Production keeps ASP.NET Core's
        // known proxy/network restrictions unless the host configures them explicitly.
        if (reverseProxy.TrustAllProxiesInDevelopment && environment.IsDevelopment())
        {
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        }
    }

    private static void ApplyTrustedProxies(ForwardedHeadersOptions options, ReverseProxyOptions reverseProxy)
    {
        if (TrustedProxies.Parse(reverseProxy.TrustedProxies) is not { } proxies)
        {
            return;
        }

        if (proxies.IsNone)
        {
            options.ForwardedHeaders = ForwardedHeaders.None;
            return;
        }

        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        if (reverseProxy.Enabled)
        {
            options.ForwardedHeaders |= ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedPrefix;
        }

        // Every hop that is a listed proxy is read, however many there are.
        options.ForwardLimit = null;
        TrustOnly(options, proxies);
    }

    private static void TrustOnly(ForwardedHeadersOptions options, TrustedProxies proxies)
    {
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var address in proxies.Addresses)
        {
            options.KnownProxies.Add(address);
        }

        foreach (var network in proxies.Networks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }
}
