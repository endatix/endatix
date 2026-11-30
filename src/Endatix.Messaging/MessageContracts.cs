using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>An identifier-only message with application headers. DeliveryCount is the number of prior deliveries to this queue.</summary>
[Experimental("ENDATIX0007")]
public sealed record Envelope(string MessageId, string Topic, string Body, IReadOnlyDictionary<string, string> Headers, int DeliveryCount = 0);

/// <summary>Topics routed to one queue. DeliveryLimit bounds redeliveries; a default deadline uses the transport's finite handler deadline.</summary>
[Experimental("ENDATIX0007")]
public sealed record Subscription(string Queue, IReadOnlyList<string> Topics, int DeliveryLimit = 5, TimeSpan HandlerDeadline = default);

/// <summary>Intake from one queue, limited to the caller's free slots. Zero pauses intake until a new consumer is started.</summary>
[Experimental("ENDATIX0007")]
public sealed record ConsumerSettings(string Queue, int Prefetch);

/// <summary>The settlement decision for one delivery.</summary>
[Experimental("ENDATIX0007")]
public enum Outcome
{
    /// <summary>Processing completed. Remove the delivery.</summary>
    Ack,
    /// <summary>Request immediate, counted redelivery up to the subscription limit. Jobs alone schedules job retries.</summary>
    Retry,
    /// <summary>Move directly to this subscription's dead letters.</summary>
    DeadLetter
}

/// <summary>No declared queue accepted the topic.</summary>
[Experimental("ENDATIX0007")]
public sealed class UnroutableMessageException(string topic) : Exception($"No queue is bound to topic '{topic}'.");
