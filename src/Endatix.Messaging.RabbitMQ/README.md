# Endatix.Messaging.RabbitMQ

Publishes [Endatix platform events](https://github.com/endatix/endatix/tree/main/src/Endatix.Messaging) to RabbitMQ quorum queues, receives them, and counts and sends back their dead letters. It never creates a queue: infrastructure creates them, and the package refuses one that could lose messages. Needs RabbitMQ 4.3 or later, tested with 4.4.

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

This registers `IMessagePublisher`, `IMessageConsumer` and `IDeadLetterAdmin` from `Endatix.Messaging`, whose README shows how to use them. The two addresses are required, and the host does not start without them:

| Setting under `Endatix:Messaging:RabbitMq` | Value |
| --- | --- |
| `ConnectionString` | `amqps://user:password@host/vhost`, with special characters escaped. It is a secret |
| `ManagementUri` | The management API of the same broker, such as `https://host:15671/api/`, without a user |
| `ConfirmTimeout` | How long a publish waits to be taken and confirmed. Optional, 10 seconds by default |

The user needs no administrator rights, and no `configure` right:

- the `management` tag and access to the virtual host, to read the queue settings
- `read` on the queues and their `.dlq` queues, to receive and to count and send back dead letters
- `write` on `amq.default`, to publish and to send dead letters back

With `rabbitmqctl`, for the queue `reporting`: `set_permissions -p <vhost> <user> "^$" "^amq\.default$" "^reporting(\.dlq)?$"` and `set_user_tags <user> management`. `read` also lets the user purge those queues, so give it only the queues this host uses.

## The queues

Infrastructure creates the queues, such as Terraform, a Helm chart, or in a small Compose setup RabbitMQ loading a definitions file. Each queue is a pair: the work queue and `<queue>.dlq` for its dead letters. Both are durable, not exclusive and not auto-deleted, with these arguments:

| Argument | Work queue | `<queue>.dlq` |
| --- | --- | --- |
| `x-queue-type` | `quorum` | `quorum` |
| `x-overflow` | `reject-publish` | `reject-publish` |
| `x-delivery-limit` | the queue's limit, `0` or more | `-1` |
| `x-dead-letter-strategy` | `at-least-once` | |
| `x-dead-letter-exchange` | empty, the default exchange | |
| `x-dead-letter-routing-key` | `<queue>.dlq` | |
| `x-expires` | not set | not set |
| `x-message-ttl` | | not set |

An empty cell means the check accepts any value.

- The delivery limit is how often a message is delivered again after a failed delivery: with 2, the handler sees it with `DeliveryCount` 0, 1 and 2, and then it goes to `<queue>.dlq`.
- The dead-letter queue needs `-1` because a dead letter keeps the delivery count it arrived with. With a limit, a redrive that loses its connection could delete it.
- AMQP limits a queue name to 255 bytes, so a work queue's name may have at most 251 bytes in UTF-8, leaving room for `.dlq`.
- A policy can set or override most of these, so policies are checked too. When an argument and a policy both set a value, both must be right.

The pair for a queue `reporting` with delivery limit 5, as the `queues` of a [definitions file](https://www.rabbitmq.com/docs/definitions), which RabbitMQ imports through the management API or loads at boot with `load_definitions`. A file loaded at boot must also hold the `vhosts`, `users` and `permissions` the broker needs, because the node then does not create its default ones:

```json
{
  "queues": [
    {
      "name": "reporting.dlq",
      "vhost": "/",
      "durable": true,
      "auto_delete": false,
      "arguments": {
        "x-queue-type": "quorum",
        "x-overflow": "reject-publish",
        "x-delivery-limit": -1
      }
    },
    {
      "name": "reporting",
      "vhost": "/",
      "durable": true,
      "auto_delete": false,
      "arguments": {
        "x-queue-type": "quorum",
        "x-overflow": "reject-publish",
        "x-delivery-limit": 5,
        "x-dead-letter-strategy": "at-least-once",
        "x-dead-letter-exchange": "",
        "x-dead-letter-routing-key": "reporting.dlq"
      }
    }
  ]
}
```

`ConsumeAsync` and `RedriveAsync` first check the broker and both queues through the management API. They refuse a broker older than 4.3, a missing queue, and a queue whose settings differ from the table, because it could lose messages; the error names each setting. Nothing is ever created, changed or deleted to make a queue fit. The check cannot see:

- a policy or a queue that changes later
- whether the work queue has the delivery limit its subscribers expect: it accepts any limit of `0` or more, because the consumer is not told which one
- how another publisher works. It must publish as mandatory, wait for the confirmation, and send again when there is none. `IMessagePublisher` does all three but the last, which is the caller's

## Publishing

- Each publish goes through the default exchange straight to the named queue, as mandatory, so a missing queue fails it instead of dropping the message. It completes only after RabbitMQ confirmed it. A publish that RabbitMQ refuses (a full queue nacks it) or returns as unroutable, or that is not confirmed within `ConfirmTimeout`, throws `MessageNotConfirmedException`; a cancelled one throws `OperationCanceledException`.
- The message is persistent, its content type is `application/cloudevents+json`, its message id is the event's `Id`, and its body is the `CloudEvent` as JSON. It carries no `x-delivery-count` header, so a consumer reads it as a first delivery; the client adds only its own `x-dotnet-pub-seq-no`. AMQP limits the message id and the queue name to 255 bytes, so a longer one is an `ArgumentException`.
- Publishing has a connection of its own: RabbitMQ stops reading from a connection that publishes during a memory or disk alarm, and on the consumers' connection that would hold up their answers. The first publish or read of `CanPublish` starts opening the connection, which is tried again every second until it opens. The first failure is logged as a warning with the client's exception, and a publish that gives up because the connection never opened names the reason, such as `ACCESS_REFUSED` for a wrong password, and carries that exception as its inner one. After that the client reconnects it by itself after a loss.
- Each publish has a channel to itself, kept for the next one afterwards. A channel RabbitMQ closes over one publish, such as a message over its `max_message_size`, fails only that publish. At most 64 channels are open; a further publish waits for one at most `ConfirmTimeout`, then fails having sent nothing.
- While RabbitMQ blocks the connection for an alarm, or the connection is lost and not yet back, `CanPublish` is false and nothing new is sent. A publish waits for that to end at most `ConfirmTimeout`, then fails having sent nothing, so nothing is lost and the caller can retry. A publish already sent when the block starts waits until the alarm clears, because RabbitMQ keeps what it was sent and confirms it then, and gets its full `ConfirmTimeout` again from the unblock. Only the caller's token ends that wait.
- `CanPublish` is false until the connection has opened, and then follows the connection's own events. RabbitMQ blocks a connection only when it next publishes, so the first publish during an alarm is still sent and waits for the unblock; from then on `CanPublish` is false. A recovered connection counts as unblocked until RabbitMQ blocks it again.
- A connection lost after a publish was sent fails it, though the queue may hold the message.
- A publish checks neither the broker's version nor the queue's settings, only that the queue exists. A host that only publishes learns of an unsafe queue from the consumer, which refuses to start.
- Stopping the host waits at most 3 seconds for RabbitMQ to close the connection, also during an alarm, when RabbitMQ answers no close.

## Behaviour

- Each free slot uses one channel, and all consumers of a host share one connection. So all free slots of a host together must fit in the broker's `channel_max`, 256 by default in 4.4 (2047 in 4.3), with one channel to spare for counting dead letters. A consumer that does not fit fails to start.
- After a lost connection, a deleted queue or a broker restart, the consumer subscribes again by itself, trying every second. Messages it had not settled are delivered again, and a late answer for one of them has no effect. RabbitMQ counts such a delivery towards the limit.
- Each lost connection is one warning in the log, because every message in hand then comes back as a counted delivery.
- When the broker does not answer while a consumer stops, the consumer waits 5 seconds and then ends without it. A message that was just arriving can then count as a delivery. Running handlers still get the time until their deadline.
- `TryAgain`, an exception and a missed deadline count towards the delivery limit. Stopping the consumer does not.
- Each subscription sets its own consumer timeout, `HandlerDeadline` plus one minute, which wins over the broker's and the queue's. At a consumer timeout RabbitMQ takes the message back while the handler may still run, and does not count that towards the delivery limit, so with the broker's 30 minutes a longer deadline could repeat a message forever. RabbitMQ takes a timeout for each consumer only from 4.3 on, so `ConsumeAsync` and `RedriveAsync` refuse an older broker.
- A queue's dead letters are in the queue `<queue>.dlq`, which `CountAsync` counts and `RedriveAsync` empties.
- `RedriveAsync` sends back the dead letters that are there when it starts. It removes each one only after the queue confirmed it, waiting at most 10 seconds. It uses a connection of its own, so a broker that blocks publishers does not hold up the consumers. When it fails, that dead letter stays, and the message can then also be in the queue.
- The publishing connection logs one warning when it cannot be opened, is lost or is blocked, and one line when it is back or unblocked.
- The password and the connection string are never logged.

## License

This package uses [RabbitMQ.Client](https://github.com/rabbitmq/rabbitmq-dotnet-client) under the Apache License 2.0. See `THIRD-PARTY-NOTICES` in the package.
