using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Delivery.Contracts;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryPlanner(DeliveryPlanning planning, DeliveryAdvancement advancement, DeliveryDispatch dispatch) : IDeliveryPlanner
{
    public async Task<DeliveryRun> PlanAsync(DeliveryDestination destination, MessageInput message, CancellationToken ct)
    {
        var row = await planning.SaveAsync(destination, message, ct);
        await dispatch.EnqueueAsync([row.Identity], ct);
        return row.Identity;
    }

    public async Task<Result<DeliveryRun>> ResendAsync(DeliveryRun expected, long userId, CancellationToken ct)
    {
        var result = await advancement.ResendAsync(expected, userId, ct);
        if (result.IsSuccess)
        {
            await dispatch.EnqueueAsync([result.Value], ct);
        }
        return result;
    }

    public Task UnblockAsync(DeliveryProducer producer, CancellationToken ct) => advancement.UnblockAsync(producer, ct);

    public Task CancelAsync(DeliveryProducer producer, CancellationToken ct) => advancement.CancelAsync(producer, DateTimeOffset.UtcNow, ct);
}
