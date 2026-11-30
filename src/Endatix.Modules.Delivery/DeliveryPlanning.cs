using System.Globalization;
using Endatix.Core.Abstractions;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryPlanning(DeliveryDbContext db, DeliveryWrites writes, IDateTimeProvider clock)
{
    internal async Task<DeliveryRecord> SaveAsync(DeliveryDestination destination, MessageInput input, CancellationToken ct)
    {
        var producer = destination.Producer;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(producer.TenantId);
        ValidateKey(input.EventKey, 256);
        ValidateKey(destination.TriggerKey, 256);
        ValidateKey(destination.TargetKind, 64);
        ValidateKey(producer.Kind, 64);
        var key = string.Create(CultureInfo.InvariantCulture, $"plan:{producer.TenantId}");
        await using var transaction = await writes.BeginAsync(key, ct);
        var row = await FindAsync(destination, ct) ?? await InsertAsync(destination, input, ct);
        await transaction.CommitAsync(ct);
        return row;
    }

    private Task<DeliveryRecord?> FindAsync(DeliveryDestination destination, CancellationToken ct) =>
        db.Deliveries.SingleOrDefaultAsync(d => d.TenantId == destination.Producer.TenantId
            && d.ProducerKind == destination.Producer.Kind && d.ProducerId == destination.Producer.Id
            && d.TargetKind == destination.TargetKind && d.TargetId == destination.TargetId
            && d.TriggerKey == destination.TriggerKey, ct);

    private async Task<DeliveryRecord> InsertAsync(DeliveryDestination destination, MessageInput input, CancellationToken ct)
    {
        var tenant = destination.Producer.TenantId;
        var message = await db.Messages.SingleOrDefaultAsync(m => m.TenantId == tenant && m.EventKey == input.EventKey, ct);
        message ??= db.Messages.Add(DeliveryMessage.Capture(tenant, input, clock.UtcNow)).Entity;
        var row = NewDelivery(destination, message);
        db.Deliveries.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    private DeliveryRecord NewDelivery(DeliveryDestination destination, DeliveryMessage message)
    {
        var row = new DeliveryRecord
        {
            TenantId = destination.Producer.TenantId,
            ProducerKind = destination.Producer.Kind,
            ProducerId = destination.Producer.Id,
            TargetKind = destination.TargetKind,
            TargetId = destination.TargetId,
            TriggerKey = destination.TriggerKey,
            MessageId = message.Id,
            CreatedAt = clock.UtcNow
        };
        if (!message.CanSend)
        {
            row.Change("failed", "content_too_large", clock.UtcNow);
        }

        return row;
    }

    // SQL Server pads comparisons with spaces. Accept the same identity on both providers.
    private static void ValidateKey(string key, int length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(key.Length, length);
        if (key.EndsWith(' '))
        {
            throw new ArgumentException("A delivery key must not end in a space.", nameof(key));
        }
    }
}
