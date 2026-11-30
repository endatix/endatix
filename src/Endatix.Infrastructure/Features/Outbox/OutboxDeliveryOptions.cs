namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// How the outbox relay delivers, bound from <c>Endatix:Outbox</c> and read once at startup.
/// </summary>
public sealed class OutboxDeliveryOptions
{
    public const string SectionName = "Endatix:Outbox";

    /// <summary>An explicit delivery mode takes precedence over the legacy switch.</summary>
    public OutboxDeliveryMode? Delivery { get; set; }

    internal OutboxDeliveryMode EffectiveDelivery =>
        Delivery ?? (DeliverToJobQueue ? OutboxDeliveryMode.JobQueue : OutboxDeliveryMode.Inline);

    /// <summary>
    /// Delivers each message by enqueuing one background job per subscriber, instead of running every subscriber
    /// inside the relay. Needs the Jobs module; with the module off the relay pauses rather than
    /// lose messages. Every inline outbox handler must have a matching job subscription, or startup fails. Off by
    /// default.
    /// </summary>
    public bool DeliverToJobQueue { get; set; }
}

/// <summary>Where the relay hands off a message.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public enum OutboxDeliveryMode
{
    /// <summary>Run the registered handlers inside the relay.</summary>
    Inline,
    /// <summary>Have the relay enqueue subscriber jobs.</summary>
    JobQueue,
    /// <summary>Publish the event ID and let subscribers enqueue their own jobs.</summary>
    Broker
}
