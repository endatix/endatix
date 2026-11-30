using Endatix.Core.Abstractions;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryPreparation(DeliveryTargets targets, DeliveryWrites writes, IDateTimeProvider clock)
{
    internal async Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct)
    {
        var prepared = await targets.Get(claim.Destination.TargetKind).PrepareAsync(claim, ct);
        if (prepared is not Preparation.Ready)
        {
            await writes.UpdateAsync(claim.Binding.Delivery, row => Task.FromResult(
                row?.Ready(claim.Binding) == true && ApplyPreparation(row, prepared)), ct);
        }

        return prepared;
    }

    private bool ApplyPreparation(DeliveryRecord row, Preparation prepared)
    {
        switch (prepared)
        {
            case Preparation.Skip skip:
                row.Change("skipped", skip.Reason, clock.UtcNow);
                break;
            case Preparation.Block block:
                row.Change("blocked", block.Reason, clock.UtcNow);
                break;
            case Preparation.Defer defer:
                row.Schedule(defer.Until);
                break;
        }
        return true;
    }

}
