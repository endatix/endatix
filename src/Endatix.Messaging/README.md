# Endatix.Messaging

The receiving side of Endatix platform events: the message, the records for its body, and the interface a consumer uses. It contains no broker connection, and it does not publish or create queues.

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
    var change = delivery.Message.ReadData<SubmissionUpdatedV1>();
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

`ReadData<T>()` reads the body into the record of one event version. It throws `InvalidMessageException`, which sends the message to the dead letters, when the message is another event or version, or when a required field is missing or null. Fields the record does not know are ignored. An optional field without a value is left out when writing, and an explicit null is refused when reading, as the schema does. Reading refuses a list of fixed values, such as `changes`, when it is empty, repeats a value, or holds a value the version does not define. The record does not check the schema's patterns, so an id such as `12a` is read as it is.

A consumer that reads two versions asks first: `message.Carries<T>()` tells, without an exception, whether the message is that event and version.

## Event schemas

The contract is in [`contracts/events`](https://github.com/endatix/endatix/tree/main/contracts/events): one JSON Schema per event and version, an example message for each, and `asyncapi.yaml`, which lists them. The records in `Events/` are generated from the schemas and committed. The build does not generate them.

To add an event or an optional field:

1. Edit or add `contracts/events/<event>.v<version>.json`. A new file also needs `examples/<same name>` and an entry in `asyncapi.yaml`.
2. Run `dotnet run --project tools/EventContracts` from the repository root.
3. Commit the schema and the record together. A test fails when they differ.

A field is a `string` (with a `pattern` if useful), a `string` with an `enum`, or an `array` of the latter with `minItems: 1` and `uniqueItems: true`. The generator refuses anything else and names the field. Add support for another kind with the first event that needs it.

Writing a record does not check it against the schema. The producer's own tests must validate the message it writes.

Removing or renaming a field, changing its meaning, making it required, or allowing a new value in a fixed list needs a new version. Consumers learn the new version before the producer sends it. No check enforces this yet.
