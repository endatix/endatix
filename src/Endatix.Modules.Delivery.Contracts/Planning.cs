using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Modules.Delivery.Contracts;

/// <summary>Immutable content identified by a tenant-local event key.</summary>
[Experimental("ENDATIX0014")]
public sealed record MessageInput(string EventKey, string? EventType, string ContentType, string Content, DateTimeOffset OccurredAt);

/// <summary>The owner against which the caller's access is checked.</summary>
[Experimental("ENDATIX0014")]
public sealed record DeliveryProducer(long TenantId, string Kind, long Id);

/// <summary>One target's idempotent delivery of a trigger.</summary>
[Experimental("ENDATIX0014")]
public sealed record DeliveryDestination(DeliveryProducer Producer, string TargetKind, long TargetId, string TriggerKey);

/// <summary>A record and the run the caller observed. Mutations refuse a stale run.</summary>
[Experimental("ENDATIX0014")]
public sealed record DeliveryRun(long TenantId, long DeliveryId, int Run);

/// <summary>Creates deliveries and advances eligible records using their original message.</summary>
[Experimental("ENDATIX0014")]
public interface IDeliveryPlanner
{
    /// <summary>Save the message once and enqueue the first run idempotently.</summary>
    Task<DeliveryRun> PlanAsync(DeliveryDestination destination, MessageInput message, CancellationToken ct);
    /// <summary>Enqueue a new run of the saved message on an eligible delivery.</summary>
    Task<Result<DeliveryRun>> ResendAsync(DeliveryRun expected, long userId, CancellationToken ct);
    /// <summary>Advance blocked deliveries belonging to this producer.</summary>
    Task UnblockAsync(DeliveryProducer producer, CancellationToken ct);
    /// <summary>Cancel blocked deliveries belonging to this producer.</summary>
    Task CancelAsync(DeliveryProducer producer, CancellationToken ct);
}

/// <summary>Implemented by the module that owns the producer. The caller is the scoped principal.</summary>
[Experimental("ENDATIX0014")]
public interface IDeliveryProducerAccess
{
    /// <summary>Stable kind of producer whose access this registration evaluates.</summary>
    string ProducerKind { get; }
    /// <summary>Whether the current principal may read this producer’s delivery history.</summary>
    Task<bool> CanReadAsync(DeliveryProducer producer, CancellationToken ct);
    /// <summary>Whether the current principal may resend this producer’s deliveries.</summary>
    Task<bool> CanResendAsync(DeliveryProducer producer, CancellationToken ct);
}
