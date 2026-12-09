namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// An inline outbox handler whose work must neither fail its message nor repeat when the relay retries it, such as a
/// chat post. <see cref="CompositeIntegrationEventPublisher"/> runs it before the message's other handlers, only on
/// the message's first attempt, and logs what it throws instead of failing the message.
/// </summary>
/// <remarks>
/// The relay counts only failed attempts, so a row redelivered before it was marked sent (a stopped or crashed node,
/// a failed mark, a tick that outlasted its lease) still reads as a first attempt, and the work may run again then.
/// A message the composite rejects before any handler runs (app-level work given a tenant row) never reaches it.
/// </remarks>
internal interface IBestEffortOutboxHandler : IOutboxIntegrationEventHandler;
