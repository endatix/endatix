using OpenIddict.Server;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class PairedRequestHandler(InteractionWrites writes, IOpenIddictServerDispatcher dispatcher)
    : IOpenIddictServerHandler<ProcessRequestContext>
{
    public ValueTask HandleAsync(ProcessRequestContext context) =>
        new(writes.RunAsync(context, () => context.EndpointType == OpenIddictServerEndpointType.Authorization
            ? new OpenIddictServerHandlers.Authentication.HandleAuthorizationRequest(dispatcher).HandleAsync(context)
            : new OpenIddictServerHandlers.Device.HandleDeviceAuthorizationRequest(dispatcher).HandleAsync(context)));
}
