using Endatix.Infrastructure.Features.WebHooks;

namespace Endatix.Infrastructure.Features.BackgroundJobs.Handlers;

internal sealed record JobDestination(TaskInstructions? Endpoint, string? Refusal)
{
    internal static JobDestination Missing => new(null, WebHookDeliveryJobHandler.EndpointGone);
}

internal sealed class WebHookJobDestinationReader(WebHookEventConfigReader config)
{
    internal async Task<JobDestination> FindAsync(WebHookDeliveryPayload payload, WebHookEventLookup lookup, CancellationToken ct)
    {
        if (!payload.HasOwner || !payload.Generation.HasValue)
        {
            return new(null, "The queued webhook does not identify its original destination. No delivery was attempted.");
        }
        var resolved = await config.ResolveAsync(lookup, ct);
        if (resolved.Event is not { IsEnabled: true })
        {
            return new(null, WebHookDeliveryJobHandler.EventDisabled);
        }
        return FindBoundDestination(payload, resolved);
    }

    private static JobDestination FindBoundDestination(WebHookDeliveryPayload payload, ResolvedWebHookEvent resolved)
    {
        var (endpoint, _) = resolved.SelectDestination(payload.EndpointKey);
        if (endpoint == null)
        {
            return JobDestination.Missing;
        }
        if (!Uri.IsWellFormedUriString(endpoint.Url, UriKind.Absolute))
        {
            return new(null, WebHookDeliveryJobHandler.InvalidUrl);
        }
        var binding = resolved.Bind(payload.EndpointKey);
        return payload.Generation == binding.Generation && payload.OwnerFormId == binding.OwnerFormId
            ? new(TaskInstructions.ForDestination(endpoint, binding), null) : JobDestination.Missing;
    }
}
