# Endatix.Messaging

Endatix platform events over a queue: the message, and the interfaces to create queues, publish to them and receive from them. It contains no broker connection; a transport package such as `Endatix.Messaging.RabbitMQ` implements the interfaces.

These types are experimental (`ENDATIX0015`): their C# signatures may change between releases.

>[!TIP]
>**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET. It is designed for building secure, scalable, and integrated form-centric applications that work with SurveyJS.

## Installation:

```bash
dotnet add package Endatix.Messaging
```

## Creating queues

```csharp
await queues.EnsureAsync(new QueueDefinition("reporting", DeliveryLimit: 5), cancellationToken);
```

`IQueueSetup.EnsureAsync` creates the work queue, with the settings a consumer accepts and a place for its dead letters, which the broker keeps with the queue. A second call with the same definition changes nothing. A queue that already exists with other settings, another delivery limit included, is an `InvalidOperationException`, and nothing is changed to make it fit. A name the broker cannot hold, such as one too long, is an `ArgumentException`; each transport's README lists its limits. The queue's owner calls it, usually at startup, with credentials that may create queues; publishers and consumers do not need that right.

`DeliveryLimit` is how often a message is delivered again after a failed delivery: with 2, the handler sees it with `DeliveryCount` 0, 1 and 2, and then it goes to the dead letters.

## Publishing

```csharp
await publisher.PublishAsync("reporting", new CloudEvent
{
    Id = "1462938475610112345",
    Source = "/endatix/forms",
    Type = "submission.updated",
    DataSchema = "https://docs.endatix.com/schemas/submission.updated.v1.yaml",
    Data = JsonSerializer.SerializeToElement(change, EventJson.Options)
}, cancellationToken);
```

- `PublishAsync` puts one event in one existing queue, and completes only once the broker has confirmed that the queue holds it. To reach several queues, call it once for each.
- It throws `MessageNotConfirmedException` when the queue does not exist, refused the event or did not confirm it in time, or the broker could not be reached. The exception's message names the queue and the event's id and type, never its data, so it can be logged and stored.
- After a failure the queue may still hold the event. Publishing it again can then deliver it twice, with the same `Id`, which a consumer must cope with anyway.
- It throws `ArgumentException`, naming what is wrong, for a blank queue name, for an event a consumer could not read, and for a queue name or event id the broker cannot carry, such as one too long; each transport's README lists its limits.
- `CanPublish` is false while the broker cannot take a publish now, such as while it blocks or throttles publishing, or while no connection to it is open yet or any more. Reading it starts connecting, so it turns true without a publish having to fail first. Check it before taking work you will publish, such as claiming outbox rows, so an outage does not spend that work's attempts. A publish started anyway sends nothing and fails once the confirm timeout passes; nothing is lost, and the caller retries later.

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
- Disposing the consumer stops it: it takes no new messages, cancels the handlers' tokens and waits for each handler to end, at most until its deadline. A delivery not yet settled then goes back to its queue. The token passed to `ConsumeAsync` cancels only the start.
- The same event can arrive twice, with the same `Id`, also while an earlier handler still runs past its deadline. The handler must cope with that and must watch its token.
- `IDeadLetterAdmin` counts a queue's dead letters and sends them back to that queue. It takes the name of the work queue, whose dead letters the broker keeps with it.

## The message

A message is one [CloudEvents 1.0](https://cloudevents.io) JSON object (structured mode), read into `CloudEvent`. `tenantid` and `traceparent` are extension attributes. Ids are strings, because some languages cannot hold a 64-bit number exactly.

`ReadData<T>(type, version, options)` reads the body of one version of one event into a type of your choice. It throws `InvalidMessageException`, which sends the message to the dead letters with the reason, in three cases:

- The message is another event or another version.
- There is no body.
- The type refuses the body with a `JsonException` or an `ArgumentException`. The reason holds nothing from the body; the inner exception can, so do not log it.

Pass the JSON settings that come with the type. `SubmissionUpdatedV1` above comes from the package `Endatix.Contracts`, which this one does not depend on, so its settings are that package's `EventJson.Options`. With other settings, valid messages can be refused and go to the dead letters.

`DataVersion` is for a consumer that reads two versions: `switch` on it to pick the type. It comes from the file name that ends `dataschema`, and is null when that file is not a schema of the message's `Type`.
