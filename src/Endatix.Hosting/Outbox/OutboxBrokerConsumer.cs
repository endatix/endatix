using System.Diagnostics;
using System.Globalization;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Outbox.Engine;

namespace Endatix.Hosting.Outbox;

internal sealed class OutboxBrokerConsumer(IRepository<OutboxMessage> messages, OutboxRecipientPlans plans, IBackgroundJobQueue jobs)
{
    private static readonly ActivitySource _source = new(OutboxTelemetry.SourceName);

    internal async Task<Outcome> ConsumeAsync(OutboxJobSubscription subscription, Envelope envelope, CancellationToken token)
    {
        var message = await ReadAsync(envelope, token);
        if (message is null || message.EventType != subscription.EventType || envelope.Topic != message.EventType)
        {
            return Outcome.DeadLetter;
        }
        using var activity = StartConsumerActivity(envelope);
        var batches = await plans.BatchesAsync(message, subscription, token);
        foreach (var batch in batches)
        {
            await jobs.EnqueueManyAsync(batch.Jobs, token);
            await plans.RecordEnqueuedAsync(batch, token);
        }
        return Outcome.Ack;
    }

    private static Activity? StartConsumerActivity(Envelope envelope)
    {
        ActivityContext.TryParse(envelope.Headers.GetValueOrDefault(BrokerIntegrationEventPublisher.TRACE_HEADER), null, true, out var parent);
        return _source.StartActivity("outbox.consume", ActivityKind.Consumer, parent);
    }

    private async Task<IOutboxMessage?> ReadAsync(Envelope envelope, CancellationToken token)
    {
        if (envelope.Body != envelope.MessageId ||
            !long.TryParse(envelope.Body, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
            !long.TryParse(envelope.Headers.GetValueOrDefault(BrokerIntegrationEventPublisher.TENANT_HEADER),
                NumberStyles.None, CultureInfo.InvariantCulture, out var tenantId))
        {
            return null;
        }
        var row = await messages.FirstOrDefaultAsync(new OutboxMessageByIdForTenantSpec(id, tenantId), token);
        return row is null ? null : LegacyOutboxEvents.Translate(new OutboxMessageView(row));
    }
}
