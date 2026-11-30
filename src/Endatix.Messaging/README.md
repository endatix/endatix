# Endatix.Messaging

`IMessagePublisher` publishes identifier-only messages. Each queue subscribed to the topic receives a copy, even when its consumer is offline on a durable transport. A publish to an unbound topic throws `UnroutableMessageException`. Two publishes with the same message ID are two deliveries; subscribers that need deduplication use the ID.

`IMessageConsumer` takes a `ConsumerSettings` with the queue name and the maximum number of outstanding deliveries. Set prefetch to the number of free processing slots. Zero pauses intake. Dispose the returned consumer and start another with a new limit when capacity changes.

Handlers return `Ack`, `Retry` for immediate counted redelivery, or `DeadLetter`. The subscription's delivery limit bounds redelivery. Job retry schedules belong to Jobs.

These contracts are experimental (`ENDATIX0007`). The package contains no transport implementation.
