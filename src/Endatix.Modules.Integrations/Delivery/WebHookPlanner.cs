using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Endatix.Outbox.Engine;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class WebHookPlanner(IntegrationsDbContext db, IDeliveryPlanner planner) : IOutboxWork<WebHookPlanner>
{
    public static string JobType => "PlanWebHookDeliveries";
    public static IReadOnlyCollection<string> HandledEventTypes => WebHookEvents.EventTypes;

    public OutboxWork Read(IOutboxMessage message) => OutboxWork.For(WebHookEvent.Read(message), PlanAsync);

    private async Task PlanAsync(WebHookEvent trigger, CancellationToken ct)
    {
        var rows = await db.Endpoints.AsNoTracking().Where(e => e.TenantId == trigger.TenantId && e.IsEnabled
            && (e.FormId == null || e.FormId == trigger.FormId)).Select(e => new { e.Id, e.EventTypesJson }).ToListAsync(ct);
        foreach (var endpoint in rows.Where(e => WebHookEndpoint.IncludesEvent(e.EventTypesJson, trigger.Message.EventType)))
        {
            await planner.PlanAsync(trigger.Destination(endpoint.Id), trigger.Message, ct);
        }
    }
}
