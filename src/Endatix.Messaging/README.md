# Endatix.Messaging

The receiving side of Endatix platform events: the message and the interface a consumer uses. It contains no broker connection, and it does not publish or create queues.

These types are experimental (`ENDATIX0015`): their C# signatures may change between releases.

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
    var change = delivery.Message.ReadData<SubmissionUpdatedV1>("submission.updated", 1, EventJson.Options);
    await RefreshAsync(change.SubmissionId, cancellationToken);
    return Outcome.Done;
}, cancellationToken);
```

| Answer | What happens to the message |
| --- | --- |
| `Outcome.Done` | It leaves the queue |
| `Outcome.TryAgain` | It is delivered again at once, until the queue's delivery limit; then it goes to the dead letters |
| `Outcome.GiveUp(reason)` | It goes straight to the dead letters. The consumer logs the reason; the dead letter itself may not carry it |

- `FreeSlots` limits how many unsettled deliveries the consumer has at a time. Zero means it does not consume at all. To change it, dispose the consumer and start another.
- At the deadline, the handler's token is cancelled and the message goes back to the queue, which counts as a delivery. A handler that ignores its token keeps its free slot until it ends.
- Disposing the consumer stops it: it takes no new messages, cancels the handlers' tokens and waits for each handler to end, at most until its deadline. A delivery not yet settled then goes back to its queue without counting. The token passed to `ConsumeAsync` cancels only the start.
- The same event can arrive twice, with the same `Id`, also while an earlier handler still runs past its deadline. The handler must cope with that and must watch its token.
- `IDeadLetterAdmin` counts a queue's dead letters and sends them back to that queue. It takes the name of the work queue; the dead letters are in `<queue>.dlq`, which is created with it.

## The message

A message is one [CloudEvents 1.0](https://cloudevents.io) JSON object (structured mode), read into `CloudEvent`. `tenantid` and `traceparent` are extension attributes. Ids are strings, because some languages cannot hold a 64-bit number exactly.

`ReadData<T>(type, version, options)` reads the body of one version of one event into a type of your choice. It throws `InvalidMessageException`, which sends the message to the dead letters with the reason, in three cases:

- The message is another event or another version.
- There is no body.
- The type refuses the body with a `JsonException` or an `ArgumentException`. The reason holds nothing from the body; the inner exception can, so do not log it.

Pass the JSON settings that come with the type. `SubmissionUpdatedV1` above comes from the package `Endatix.Contracts`, which this one does not depend on, so its settings are that package's `EventJson.Options`. With other settings, valid messages can be refused and go to the dead letters.

`DataVersion` is for a consumer that reads two versions: `switch` on it to pick the type. It comes from the file name that ends `dataschema`, and is null when that file is not a schema of the message's `Type`.
