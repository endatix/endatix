using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Utils;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class WebHookTarget(IntegrationsDbContext db, WebHookRequestPreparation preparation, WebHookTransport transport) : IDeliveryTarget
{
    public string TargetKind => "webhook";
    public bool AtMostOnce => false;

    public async Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct)
    {
        var producer = claim.Destination.Producer;
        if (producer.TenantId <= 0 || producer.TenantId != claim.Binding.Delivery.TenantId || producer.Kind != "webhook_endpoint")
        {
            return new Preparation.Skip("invalid_destination");
        }
        try
        {
            var endpoint = await db.Endpoints.AsNoTracking().SingleOrDefaultAsync(e => e.Id == producer.Id && e.TenantId == producer.TenantId, ct);
            return endpoint?.SubscribesTo(claim.Message.EventType) == true
                ? await preparation.PrepareEndpointAsync(endpoint, claim.Message, ct) : new Preparation.Skip("endpoint_unavailable");
        }
        catch (Exception ex) when (IsConfigurationFault(ex))
        {
            return new Preparation.Skip("webhook_configuration_unavailable");
        }
    }

    // ArgumentException: a stored header name that collides with a built-in one. Retrying cannot fix any of these.
    private static bool IsConfigurationFault(Exception ex) =>
        ex is InvalidDataException or CryptographicException or JsonException or FormatException or ArgumentException;

    public Task<SendOutcome> SendAsync(PreparedRequest request, CancellationToken ct) =>
        transport.SendAsync((WebHookWireRequest)request, ct);
}

internal sealed record WebHookAttemptInput(WebHookEndpoint Endpoint, MessageInput Message, long Form, long Id)
{
    internal bool IsTest => Message.EventKey.StartsWith("test:", StringComparison.Ordinal);
    internal WebHookEventLookup Lookup => new(Endpoint.TenantId, Message.EventType!, Form);
}

internal sealed class WebHookRequestPreparation(ConvertedDestinationStore bindings, LegacyWebHookEnrollment enrollment, WebHookRequestSigning signing)
{
    internal async Task<Preparation> PrepareEndpointAsync(WebHookEndpoint endpoint, MessageInput message, CancellationToken ct)
    {
        var identity = ReadIdentity(message, endpoint);
        if (identity is null)
        {
            return new Preparation.Skip("invalid_webhook_message");
        }
        var input = new WebHookAttemptInput(endpoint, message, identity.Form, identity.Id);
        return await bindings.PrepareAsync(input, current => SignAsync(current, input, ct), ct);
    }

    private async Task<Preparation> SignAsync(WebHookEndpoint endpoint, WebHookAttemptInput input, CancellationToken ct)
    {
        var target = await enrollment.DestinationAsync(endpoint, input.Lookup, ct);
        var now = signing.Now;
        var keys = target is null ? [] : await enrollment.ReadAsync(target, now, ct);
        return keys is null ? new Preparation.Skip("enrollment_unavailable") :
            signing.Sign(endpoint, input.Message, new(target, input.Id, keys, now));
    }

    private sealed record EventIdentity(long Id, long Form);

    private static EventIdentity? ReadIdentity(MessageInput message, WebHookEndpoint endpoint)
    {
        using var wire = JsonDocument.Parse(message.Content);
        var root = wire.RootElement;
        var id = JsonElementReader.TryGetInt64(root, "id");
        if (id is not > 0 || !root.TryGetProperty("payload", out var payload))
        {
            return null;
        }
        var form = JsonElementReader.TryGetInt64(payload, "formId");
        var key = id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return form is > 0 && (endpoint.FormId is null || endpoint.FormId == form)
            && (message.EventKey == key || message.EventKey == $"test:{key}") ? new(id.Value, form.Value) : null;
    }

}

internal sealed record SigningContext(WebHookDestination? Target, long Id, byte[][] Keys, DateTimeOffset Now);

internal sealed class WebHookRequestSigning(ISecretProtector secrets, EndpointHeaders headers, TimeProvider clock)
{
    internal DateTimeOffset Now => clock.GetUtcNow();

    internal Preparation.Ready Sign(WebHookEndpoint endpoint, MessageInput message, SigningContext context)
    {
        var operation = WebHookOperation.BySettingsKey.Values.Single(o => o.EventName == message.EventType);
        var fields = headers.ForEvent(endpoint.TenantId, endpoint.CustomHeadersCiphertext, operation.EventName);
        var wire = new WebHookWireHeaders(message, context.Now);
        wire.Configure(operation, fields);
        if (EndpointHeaders.ReservedHeaderError(fields.Keys) is null)
        {
            wire.Standard(endpoint.SigningSecrets(secrets, context.Now));
        }
        wire.Legacy(context.Keys);
        var receipt = context.Target is null ? null : new WebHookAttempt(context.Target, context.Id);
        return new Preparation.Ready(new WebHookWireRequest(endpoint.Url, message.Content, wire.Values, receipt))
        { RequestHeaders = wire.Diagnostics };
    }

}
