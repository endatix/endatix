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
    var message = delivery.Message;
    if (message is not { Type: "submission.updated", DataVersion: 1 })
    {
        return Outcome.GiveUp($"This consumer does not read '{message.Type}' with the schema '{message.DataSchema}'.");
    }

    var change = message.ReadData<SubmissionUpdatedV1>(EventJson.Options);
    await RefreshAsync(change.SubmissionId, cancellationToken);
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

`DataVersion` is the version in the file name that ends `dataschema`. It is null when the file is not a schema of the message's `Type`. Check both before reading the body, because `ReadData` does not. A consumer that reads two versions can `switch` on them.

`ReadData<T>(options)` reads the body into a type of your choice, with the JSON settings that belong to it. `SubmissionUpdatedV1` and `EventJson.Options` above come from the package `Endatix.Events.Contracts`, which this one does not depend on. That type decides what a valid body is. When it refuses one with a `JsonException` or an `ArgumentException`, or there is no body, `ReadData` throws `InvalidMessageException`, and the consumer sends the message to the dead letters with that reason.
