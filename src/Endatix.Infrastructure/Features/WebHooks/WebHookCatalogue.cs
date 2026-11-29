using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Infrastructure.Features.Outbox;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>One deliverable event, with the schema and example of its HTTP body.</summary>
[Experimental("ENDATIX0010")]
public sealed record WebHookEventDescription(string EventName, JsonElement Schema, JsonElement Sample);

/// <summary>The events registered for delivery, described by their actual integration-event producers.</summary>
[Experimental("ENDATIX0010")]
public static class WebHookCatalogue
{
    /// <summary>All registered webhook events, ordered by integration event type.</summary>
    public static IReadOnlyList<WebHookEventDescription> Events { get; } =
        Array.AsReadOnly(WebHookEvents.EventTypes.Order(StringComparer.Ordinal).Select(Describe).ToArray());

    private static WebHookEventDescription Describe(string eventType)
    {
        WebHookEvents.TryGetOperation(eventType, out var operation);
        var producer = SampleProducer(eventType);
        var payload = producer.GetPayload();
        var captured = JsonSerializer.SerializeToElement(payload, payload.GetType(), OutboxIntegrationEventDispatcher.SerializerOptions);
        var message = new WebHookMessage<JsonElement>(1, operation, captured);
        var sample = JsonSerializer.SerializeToElement(message, WebHookServer.WireOptions);
        return new(operation.EventName, WebHookSchema.For(message, payload.GetType()), sample);
    }

    private static IIntegrationEvent SampleProducer(string eventType)
    {
        var form = Form.Create(2, new FormCreateArgs(1, "Example form", IsEnabled: true));
        return eventType switch
        {
            "form.created" => new FormCreatedEvent(form),
            "form.updated" => new FormUpdatedEvent(form),
            "form.enabled_state_changed" => new FormEnabledStateChangedEvent(form, true),
            FormDeletedEvent.EventTypeName => new FormDeletedEvent(form),
            SubmissionLifecycleEvent.EventTypes.Completed => SubmissionEvent(SubmissionLifecycleEventKind.Completed),
            SubmissionLifecycleEvent.EventTypes.Closed => SubmissionEvent(SubmissionLifecycleEventKind.Closed),
            _ => throw new InvalidOperationException("A registered webhook is missing its sample producer.")
        };
    }

    private static SubmissionLifecycleEvent SubmissionEvent(SubmissionLifecycleEventKind kind)
    {
        var submission = Submission.Create(4, new SubmissionCreateArgs(1, 2, 3, "{}", IsComplete: false, IsTestSubmission: true));
        if (kind == SubmissionLifecycleEventKind.Closed)
        {
            submission.ScreenOut();
        }
        else
        {
            submission.Update("""{"rating":5}""", 3, 2, isComplete: true);
        }

        return submission.DomainEvents.OfType<SubmissionLifecycleEvent>().Single(e => e.Kind == kind);
    }
}
