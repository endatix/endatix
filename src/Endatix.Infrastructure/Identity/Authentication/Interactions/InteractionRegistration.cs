using Endatix.Core.UseCases.Identity.OAuth;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal static class InteractionRegistration
{
    internal static void Configure(OpenIddictServerBuilder server, OAuthPairing pairing)
    {
        pairing.Validate();
        server.Services.AddSingleton(pairing);
        server.Services.AddLogging(logging => logging.AddFilter("OpenIddict.Server", LogLevel.Warning));
        server.Services.TryAddSingleton(TimeProvider.System);
        server.Services.AddScoped<InteractionStore>();
        server.Services.AddScoped<ApprovingLogin>();
        server.Services.AddScoped<InteractionWrites>();
        server.Services.AddSingleton<InteractionLimits>();
        server.Services.AddScoped<ConsentProof>();
        server.Services.AddScoped<NativeConsentAuthority>();
        server.Services.AddScoped<HubDecisionWriter>();
        server.Services.AddScoped<DeviceVerification>();
        server.Services.AddScoped<IOAuthInteractions, HubConsentService>();
        ConfigureBrowser(server, pairing);
        ConfigureDevice(server);
        server.AddEventHandler<ProcessRequestContext>(b => b.UseScopedHandler<StartThrottle>()
            .SetOrder(OpenIddictServerHandlers.InferEndpointType.Descriptor.Order + 200));
    }

    private static void ConfigureBrowser(OpenIddictServerBuilder server, OAuthPairing pairing)
    {
        server.AddEventHandler<ProcessRequestContext>(b => b.UseInlineHandler(c => BrowserInteraction.RouteResume(c, pairing))
            .SetOrder(OpenIddictServerHandlers.InferEndpointType.Descriptor.Order + 500));
        var original = OpenIddictServerHandlers.Authentication.HandleAuthorizationRequest.Descriptor;
        server.RemoveEventHandler(original);
        server.AddEventHandler<ProcessRequestContext>(b => b.AddFilter<OpenIddictServerHandlerFilters.RequireAuthorizationRequest>()
            .UseScopedHandler<PairedRequestHandler>().SetOrder(original.Order));
        server.AddEventHandler<ExtractAuthorizationRequestContext>(b => b.UseScopedHandler<BrowserInteraction>());
        server.AddEventHandler<HandleAuthorizationRequestContext>(b => b.UseScopedHandler<BrowserInteraction>());
        server.AddEventHandler<ApplyAuthorizationResponseContext>(b => b.UseScopedHandler<BrowserInteraction>().SetOrder(int.MinValue + 100));
    }

    private sealed class StartThrottle(InteractionLimits limits) : IOpenIddictServerHandler<ProcessRequestContext>
    {
        public ValueTask HandleAsync(ProcessRequestContext context)
        {
            if (context.EndpointType is OpenIddictServerEndpointType.Authorization or OpenIddictServerEndpointType.DeviceAuthorization)
            {
                var peer = context.Transaction.GetHttpRequest()?.HttpContext.Connection.RemoteIpAddress;
                if (!limits.Admit("start:" + peer))
                {
                    context.Reject(OpenIddictConstants.Errors.TemporarilyUnavailable);
                }
            }
            return default;
        }
    }

    private static void ConfigureDevice(OpenIddictServerBuilder server)
    {
        var original = OpenIddictServerHandlers.Device.HandleDeviceAuthorizationRequest.Descriptor;
        server.RemoveEventHandler(original);
        server.AddEventHandler<ProcessRequestContext>(b => b.AddFilter<OpenIddictServerHandlerFilters.RequireDeviceAuthorizationRequest>()
            .UseScopedHandler<PairedRequestHandler>().SetOrder(original.Order));
        server.AllowDeviceAuthorizationFlow().SetDeviceAuthorizationEndpointUris("connect/device")
            .SetEndUserVerificationEndpointUris("connect/verify-device");
        server.SetUserCodeLength(8).SetUserCodeCharset("0123456789ABCDEFGHJKMNPQRSTVWXYZ".Select(c => c.ToString()).ToArray())
            .SetUserCodeDisplayFormat("{0}{1}{2}{3}-{4}{5}{6}{7}");
        server.SetDeviceCodeLifetime(TimeSpan.FromMinutes(10)).SetUserCodeLifetime(TimeSpan.FromMinutes(10));
        server.AddEventHandler<HandleDeviceAuthorizationRequestContext>(b => b.UseScopedHandler<DeviceInteraction>());
        server.AddEventHandler<ApplyDeviceAuthorizationResponseContext>(b => b.UseScopedHandler<DeviceInteraction>().SetOrder(int.MinValue + 100));
        server.AddEventHandler<ExtractTokenRequestContext>(b => b.UseScopedHandler<DevicePolling>());
        ConfigureVerification(server);
    }

    private static void ConfigureVerification(OpenIddictServerBuilder server)
    {
        server.AddEventHandler<HandleEndUserVerificationRequestContext>(b => b.UseInlineHandler(c =>
        {
            c.Reject(OpenIddictConstants.Errors.AccessDenied);
            return default;
        }));
        server.AddEventHandler<ApplyEndUserVerificationResponseContext>(b => b.UseInlineHandler(c =>
        {
            if (c.Transaction.GetProperty<OAuthInteraction>(DeviceVerification.BACKCHANNEL) is not null)
            {
                c.HandleRequest();
            }

            return default;
        }).SetOrder(int.MinValue + 100));
    }
}
