using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class WebHookConversion(IRepository<OutboxMessage> messages, ConvertedDestinationStore destinations, IDeliveryPlanner planner)
{
    internal async Task<JobOutcome> ConvertAsync(long tenant, WebHookDeliveryPayload payload, CancellationToken ct)
    {
        if (tenant <= 0 || payload.OutboxMessageId <= 0 || payload.EndpointKey is not { Length: 64 } || !payload.HasOwner || payload.Generation is null)
        {
            return new JobOutcome.Failed("The queued webhook does not identify its original destination.");
        }
        var trigger = await ReadTriggerAsync(tenant, payload.OutboxMessageId, ct);
        if (trigger is null)
        {
            return new JobOutcome.Failed("The original event cannot be delivered as a webhook.");
        }
        var endpoint = await destinations.BindAsync(trigger, payload, ct);
        if (endpoint is null)
        {
            return new JobOutcome.Failed("The original webhook destination is unavailable.");
        }
        await planner.PlanAsync(trigger.Destination(endpoint.Value), trigger.Message, ct);
        return JobOutcome.Success;
    }

    private async Task<WebHookEvent?> ReadTriggerAsync(long tenant, long id, CancellationToken ct)
    {
        var row = await messages.FirstOrDefaultAsync(new OutboxMessageByIdForTenantSpec(id, tenant), ct);
        try
        {
            return row is null ? null : WebHookEvent.Read(LegacyOutboxEvents.Translate(new OutboxMessageView(row)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException or Endatix.Outbox.Engine.OutboxPermanentFailureException)
        {
            return null;
        }
    }

}

internal sealed class ConvertedDestinationStore(IntegrationsDbContext db, OriginalDestinationLease lease, LegacyWebHookEnrollment enrollment)
{
    internal async Task<long?> BindAsync(WebHookEvent trigger, WebHookDeliveryPayload payload, CancellationToken ct)
    {
        var owner = new EndpointOwner(trigger.TenantId, payload.OwnerFormId);
        var target = new WebHookDestination(new(owner.TenantId, trigger.Message.EventType!, trigger.FormId),
            owner.FormId, payload.EndpointKey, payload.Generation!.Value);
        return await lease.RunAsync(target, () => BindUnderLockAsync(trigger, target, ct), ct);
    }

    private async Task<long?> BindUnderLockAsync(WebHookEvent trigger, WebHookDestination target, CancellationToken ct)
    {
        if (!await enrollment.IsOriginalAsync(target, ct))
        {
            return null;
        }
        var binding = await OriginalBindingAsync(trigger, target, ct);
        if (binding is null || !await SaveBindingAsync(binding, ct))
        {
            return null;
        }
        return binding.EndpointId;
    }

    internal async Task<Preparation> PrepareAsync(WebHookAttemptInput input, Func<WebHookEndpoint, Task<Preparation>> prepare, CancellationToken ct)
    {
        var original = input.IsTest ? null : await db.Set<ConvertedWebHookBinding>().AsNoTracking().SingleOrDefaultAsync(b =>
            b.TenantId == input.Endpoint.TenantId && b.OutboxMessageId == input.Id && b.EndpointId == input.Endpoint.Id, ct);
        if (original is null)
        { return await prepare(input.Endpoint); }
        var target = new WebHookDestination(input.Lookup, original.OwnerFormId, Convert.ToHexStringLower(original.DestinationKey), original.Generation);
        return await lease.RunAsync<Preparation>(target, async () =>
        {
            var current = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == original.EndpointId && e.TenantId == original.TenantId, ct);
            if (current is null || !StillMatches(current, target) || !await enrollment.IsOriginalAsync(target, ct))
            {
                return new Preparation.Skip("original_destination_changed");
            }
            return await prepare(current);
        }, ct);
    }

    private static bool StillMatches(WebHookEndpoint current, WebHookDestination target) =>
        current.FormId == target.OwnerFormId && current.LegacyGeneration == target.Generation &&
        WebHookDestinations.Key(current.Url) == target.Key && current.SubscribesTo(target.Lookup.EventName);

    private async Task<ConvertedWebHookBinding?> OriginalBindingAsync(WebHookEvent trigger, WebHookDestination target, CancellationToken ct)
    {
        var candidates = await db.Endpoints.AsNoTracking().Where(e => e.TenantId == trigger.TenantId && e.FormId == target.OwnerFormId
            && e.Source == "migrated" && e.LegacyGeneration == target.Generation).ToListAsync(ct);
        var row = candidates.SingleOrDefault(e => WebHookDestinations.Key(e.Url) == target.Key && e.SubscribesTo(trigger.Message.EventType));
        return row is null ? null : new(trigger.TenantId, trigger.OutboxId, row.Id, target.OwnerFormId,
            Convert.FromHexString(target.Key), target.Generation);
    }

    private async Task<bool> SaveBindingAsync(ConvertedWebHookBinding binding, CancellationToken ct)
    {
        var bindings = db.Set<ConvertedWebHookBinding>();
        var existing = await bindings.AsNoTracking().SingleOrDefaultAsync(b => b.TenantId == binding.TenantId
            && b.OutboxMessageId == binding.OutboxMessageId && b.EndpointId == binding.EndpointId, ct);
        if (existing is not null)
        {
            return existing.OwnerFormId == binding.OwnerFormId && existing.Generation == binding.Generation
                && existing.DestinationKey.AsSpan().SequenceEqual(binding.DestinationKey);
        }
        bindings.Add(binding);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
