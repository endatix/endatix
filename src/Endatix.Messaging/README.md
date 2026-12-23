# Endatix.Messaging

The receiving side of Endatix platform events: the message and the interface a consumer uses. It contains no broker connection, and it does not publish or create queues.

These types are experimental (`ENDATIX0012`): their C# signatures may change between releases.

>[!TIP]
>**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET. It is designed for building secure, scalable, and integrated form-centric applications that work with SurveyJS.

## Installation:

```bash
dotnet add package Endatix.Messaging
```

## Receiving

```csharp
var subscription = new Subscription("reporting", FreeSlots: 4, HandlerDeadline: TimeSpan.FromSeconds(30));

await using var running = await consumer.ConsumeAsync(subscription, async (delivery, cancellationToken) =>
{
    await HandleAsync(delivery.Message, cancellationToken);
    return Outcome.Done;
}, cancellationToken);
```

| Answer | What happens to the message |
| --- | --- |
| `Outcome.Done` | It leaves the queue |
| `Outcome.TryAgain` | It is delivered again at once, until the queue's delivery limit; then it goes to the dead letters |
| `Outcome.GiveUp(reason)` | It goes straight to the dead letters. The consumer logs the reason; the dead letter itself may not carry it |

- `FreeSlots` limits how many unsettled deliveries the consumer has at a time. Zero means it does not consume at all. (A RabbitMQ prefetch of 0 means "no limit", so a transport must not pass it through.) To change it, dispose the consumer and start another.
- Disposing the consumer stops it: the handler's token is cancelled, and a delivery not yet settled goes back to its queue, never to the dead letters. The token passed to `ConsumeAsync` cancels only the start.
- The same event can arrive twice, with the same `Id`. The handler must cope with that.
- `IDeadLetterAdmin` counts a queue's dead letters and sends them back to that queue. It takes the name of the work queue; the dead letters are in `<queue>.dlq`, which is created with it.

## The message

A message is one [CloudEvents 1.0](https://cloudevents.io) JSON object (structured mode), read into `CloudEvent`. `tenantid` and `traceparent` are extension attributes. Ids are strings, because some languages cannot hold a 64-bit number exactly.
