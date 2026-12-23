using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>One message as it arrived from a queue.</summary>
/// <param name="Message">The event.</param>
/// <param name="DeliveryCount">How often this queue delivered the message before: zero the first time.</param>
[Experimental("ENDATIX0012")]
public sealed record Delivery(CloudEvent Message, int DeliveryCount);
