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

internal sealed class WebHookConversion(IRepository<OutboxMessage> messages, IntegrationsDbContext db,
    EndpointOwnerLock locks, IDeliveryPlanner planner, LegacyWebHookEnrollment enrollment)
{
    internal async Task<JobOutcome> ConvertAsync(long tenant, WebHookDeliveryPayload payload, CancellationToken ct)
    {
        if (tenant <= 0 || !payload.HasOwner || payload.Generation is null)
        {
            return new JobOutcome.Failed("The queued webhook does not identify its original destination.");
        }
        var trigger = await ReadTriggerAsync(tenant, payload.OutboxMessageId, ct);
        if (trigger is null)
        {
            return new JobOutcome.Failed("The original event cannot be delivered as a webhook.");
        }
        var endpoint = await BindAsync(trigger, payload, ct);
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

    private async Task<long?> BindAsync(WebHookEvent trigger, WebHookDeliveryPayload payload, CancellationToken ct)
    {
        var owner = new EndpointOwner(trigger.TenantId, payload.OwnerFormId);
        var target = new WebHookDestination(new(owner.TenantId, trigger.Message.EventType!, trigger.FormId),
            owner.FormId, payload.EndpointKey, payload.Generation!.Value);
        if (!await enrollment.IsOriginalAsync(target, ct))
        {
            return null;
        }
        await using var tx = await locks.BeginAsync(db, owner, ct);
        var binding = await OriginalBindingAsync(trigger, target, ct);
        if (binding is null || !await SaveBindingAsync(binding, ct))
        {
            return null;
        }
        await tx.CommitAsync(ct);
        return binding.EndpointId;
    }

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
