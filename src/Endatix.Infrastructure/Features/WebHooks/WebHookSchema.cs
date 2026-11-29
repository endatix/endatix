using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.Outbox;

namespace Endatix.Infrastructure.Features.WebHooks;

internal static class WebHookSchema
{
    private static readonly JsonSchemaExporterOptions _envelopeExport = new() { TransformSchemaNode = WireShape };

    internal static JsonElement For(WebHookMessage<JsonElement> message, Type payloadType)
    {
        var envelope = WebHookServer.WireOptions.GetJsonSchemaAsNode(message.GetType(), _envelopeExport);
        envelope["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        envelope["type"] = "object";
        var properties = envelope["properties"]!.AsObject();
        properties["eventName"] = new JsonObject { ["const"] = message.eventName };
        properties["action"] = new JsonObject { ["const"] = message.action };
        properties["payload"] = payloadType == typeof(SubmissionCompletedPayload)
            ? CompletionSchema() : PayloadSchema(payloadType, "#/properties/payload");
        return JsonSerializer.SerializeToElement(envelope);
    }

    private static JsonObject CompletionSchema()
    {
        var current = PayloadSchema(typeof(SubmissionCompletedPayload), "#/properties/payload/oneOf/0");
        var historical = PayloadSchema(typeof(SubmissionCompletedEvent.Payload), "#/properties/payload/oneOf/1");
        // Before lifecycle events, completion used this payload; v0.9.0 preceded its isTestSubmission field.
        var required = historical["required"]!.AsArray();
        required.Remove(required.Single(n => n!.GetValue<string>() == "isTestSubmission"));
        return new JsonObject { ["oneOf"] = new JsonArray(current, historical) };
    }

    private static JsonNode PayloadSchema(Type type, string location)
    {
        var options = new JsonSchemaExporterOptions { TransformSchemaNode = (ctx, node) => PayloadShape(ctx, node, location) };
        var payload = OutboxIntegrationEventDispatcher.SerializerOptions.GetJsonSchemaAsNode(type, options);
        payload["type"] = "object";
        return payload;
    }

    private static JsonNode PayloadShape(JsonSchemaExporterContext context, JsonNode schema, string location)
    {
        // The payload is exported independently of the envelope, as it is serialized independently at capture.
        if (schema is JsonObject obj && obj["$ref"]?.GetValue<string>() is { } reference && reference.StartsWith('#'))
        {
            obj["$ref"] = location + reference[1..];
        }

        return WireShape(context, schema);
    }

    private static JsonNode WireShape(JsonSchemaExporterContext context, JsonNode schema)
    {
        var type = context.TypeInfo.Type;
        if (type == typeof(long) || type == typeof(long?))
        {
            return new JsonObject { ["type"] = ScalarType(type, "string"), ["pattern"] = @"^-?(0|[1-9][0-9]*)$" };
        }

        if (type == typeof(int) || type == typeof(int?))
        {
            return new JsonObject { ["type"] = ScalarType(type, "integer") };
        }

        return RequiredWireProperties(context, schema);
    }

    private static JsonNode ScalarType(Type type, string name) =>
        Nullable.GetUnderlyingType(type) is null ? JsonValue.Create(name) : new JsonArray(name, "null");

    private static JsonNode RequiredWireProperties(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is JsonObject obj && obj["properties"] is JsonObject properties)
        {
            var required = context.TypeInfo.Properties.Where(p => properties.ContainsKey(p.Name) && p.ShouldSerialize is null);
            obj["required"] = new JsonArray([.. required.Select(p => JsonValue.Create(p.Name))]);
            obj["additionalProperties"] = false;
        }

        return schema;
    }
}
