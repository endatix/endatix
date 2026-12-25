# Endatix.Messaging.RabbitMQ

Receives [Endatix platform events](https://github.com/endatix/endatix/tree/main/src/Endatix.Messaging) from RabbitMQ quorum queues, and counts and sends back their dead letters. It does not publish events or create queues. Needs RabbitMQ 4.3 or later, tested with 4.4.

These types are experimental (`ENDATIX0015`): their C# signatures may change between releases.

>[!TIP]
>**[Endatix Platform](https://github.com/endatix/endatix)** is an open-source data collection and management library for .NET. It is designed for building secure, scalable, and integrated form-centric applications that work with SurveyJS.

## Installation:

```bash
dotnet add package Endatix.Messaging.RabbitMQ
```

## Setup

```csharp
builder.Services.AddRabbitMqMessaging();
```

This registers `IMessageConsumer` and `IDeadLetterAdmin` from `Endatix.Messaging`, whose README shows how to use them. Both settings are required, and the host does not start without them:

| Setting under `Endatix:Messaging:RabbitMq` | Value |
| --- | --- |
| `ConnectionString` | `amqps://user:password@host/vhost`, with special characters escaped. It is a secret |
| `ManagementUri` | The management API of the same broker, such as `https://host:15671/api/`, without a user |

The user needs no administrator rights:

- the `management` tag and access to the virtual host, to read the queue settings
- `read` on the queues and their `.dlq` queues
- `write` on `amq.default`, only to send dead letters back
- no `configure` right

## The queues

Whoever creates a work queue also creates `<queue>.dlq`, with these arguments. `ConsumeAsync` and `RedriveAsync` read both queues' settings first, and refuse a queue that differs, because it could lose messages. The error names each setting.

| Argument | Work queue | `<queue>.dlq` |
| --- | --- | --- |
| `x-queue-type` | `quorum` | `quorum` |
| `x-overflow` | `reject-publish` | `reject-publish` |
| `x-delivery-limit` | not `-1` | `-1` |
| `x-dead-letter-strategy` | `at-least-once` | |
| `x-dead-letter-exchange` | empty, the default exchange | |
| `x-dead-letter-routing-key` | `<queue>.dlq` | |
| `x-expires` | not set | not set |
| `x-message-ttl` | | not set |

- A policy can set or override most of these, so policies are checked too. When an argument and a policy both set a value, both must be right.
- The dead-letter queue needs `-1` because a dead letter keeps the delivery count it arrived with. With a limit, a redrive that loses its connection could delete it.

The check runs at the start only. It cannot see:

- a policy or a queue that changes later
- how the publisher works. It must publish as mandatory, wait for the confirmation, and send again when there is none

## Behaviour

- Each free slot uses one channel, and all consumers of a host share one connection. So all free slots of a host together must fit in the broker's `channel_max`, 256 by default in 4.4 (2047 in 4.3), with one channel to spare for counting dead letters. A consumer that does not fit fails to start.
- After a lost connection, a deleted queue or a broker restart, the consumer subscribes again by itself, trying every second. Messages it had not settled are delivered again, and a late answer for one of them has no effect. RabbitMQ counts such a delivery towards the limit.
- Each lost connection is one warning in the log, because every message in hand then comes back as a counted delivery.
- When the broker does not answer while a consumer stops, the consumer waits 5 seconds and then ends without it. A message that was just arriving can then count as a delivery. Running handlers still get the time until their deadline.
- `TryAgain`, an exception and a missed deadline count towards the delivery limit. Stopping the consumer does not.
- Each subscription sets its own consumer timeout, `HandlerDeadline` plus one minute, which wins over the broker's and the queue's. At a consumer timeout RabbitMQ takes the message back while the handler may still run, and does not count that towards the delivery limit, so with the broker's 30 minutes a longer deadline could repeat a message forever. RabbitMQ takes a timeout for each consumer only from 4.3 on, so `ConsumeAsync` and `RedriveAsync` refuse an older broker.
- `RedriveAsync` sends back the dead letters that are there when it starts. It removes each one only after the queue confirmed it, waiting at most 10 seconds. It uses a connection of its own, so a broker that blocks publishers does not hold up the consumers. When it fails, that dead letter stays, and the message can then also be in the queue.
- The password and the connection string are never logged.

## License

This package uses [RabbitMQ.Client](https://github.com/rabbitmq/rabbitmq-dotnet-client) under the Apache License 2.0. See `THIRD-PARTY-NOTICES` in the package.
