using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.WebHooks;

namespace Endatix.Infrastructure.Features.BackgroundJobs.Handlers;

internal sealed record JobDestinationLookup(BackgroundJobContext Job, WebHookDeliveryPayload Payload, WebHookEventLookup Event);
internal sealed record JobDestination(TaskInstructions? Endpoint, string? Refusal)
{
    internal static JobDestination Missing => new(null, WebHookDeliveryJobHandler.EndpointGone);
}

internal sealed class WebHookJobDestinationReader(WebHookEventConfigReader config, LegacyWebHookJobBindings legacyBindings)
{
    internal async Task<JobDestination> FindAsync(JobDestinationLookup lookup, CancellationToken ct)
    {
        var resolved = await config.ResolveAsync(lookup.Event, ct);
        if (resolved.Event is not { IsEnabled: true })
        {
            return new(null, WebHookDeliveryJobHandler.EventDisabled);
        }
        var (endpoint, _) = resolved.SelectDestination(lookup.Payload.EndpointKey);
        if (endpoint == null)
        {
            return JobDestination.Missing;
        }
        if (!Uri.IsWellFormedUriString(endpoint.Url, UriKind.Absolute))
        {
            return new(null, WebHookDeliveryJobHandler.InvalidUrl);
        }
        var binding = await ConfirmAsync(lookup, resolved, ct);
        return binding == null ? JobDestination.Missing : new(TaskInstructions.ForDestination(endpoint, binding), null);
    }

    private async Task<WebHookDestination?> ConfirmAsync(JobDestinationLookup lookup, ResolvedWebHookEvent resolved, CancellationToken ct)
    {
        var payload = lookup.Payload;
        var binding = resolved.Bind(payload.EndpointKey);
        if (payload.Generation.HasValue)
        {
            return payload.Generation == binding.Generation && payload.OwnerFormId == binding.OwnerFormId ? binding : null;
        }
        if (payload.OwnerFormId.HasValue)
        {
            return null;
        }
        var job = lookup.Job;
        var candidate = new LegacyWebHookJobBinding(job.TenantId, job.JobId, payload.OutboxMessageId,
            binding.Key, binding.OwnerFormId, binding.Generation);
        var mayAdopt = job.AttemptCount == 1 && resolved.HasLegacyContinuity(binding);
        return await legacyBindings.ConfirmAsync(candidate, mayAdopt, ct) ? binding : null;
    }
}
