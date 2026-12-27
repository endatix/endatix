using System.Diagnostics.CodeAnalysis;

namespace Endatix.Messaging;

/// <summary>One message as it arrived from a queue.</summary>
/// <param name="Message">The event.</param>
/// <param name="DeliveryCount">
/// How often this queue delivered the message before: zero the first time, whatever number the broker starts from.
/// </param>
[Experimental("ENDATIX0015")]
public sealed record Delivery(CloudEvent Message, int DeliveryCount);
