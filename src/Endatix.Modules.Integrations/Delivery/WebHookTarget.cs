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

internal sealed class WebHookTarget(IntegrationsDbContext db, ISecretProtector secrets, EndpointHeaders headers,
    LegacyWebHookEnrollment enrollment, TimeProvider clock, WebHookTransport transport) : IDeliveryTarget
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
                ? await PrepareEndpointAsync(endpoint, claim.Message, ct) : new Preparation.Skip("endpoint_unavailable");
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException or JsonException or FormatException)
        {
            return new Preparation.Skip("webhook_configuration_unavailable");
        }
    }

    private async Task<Preparation> PrepareEndpointAsync(WebHookEndpoint endpoint, MessageInput message, CancellationToken ct)
    {
        var identity = ReadIdentity(message, endpoint);
        if (identity is null)
        {
            return new Preparation.Skip("invalid_webhook_message");
        }
        var original = await db.Set<ConvertedWebHookBinding>().AsNoTracking().SingleOrDefaultAsync(b =>
            b.TenantId == endpoint.TenantId && b.OutboxMessageId == identity.Id && b.EndpointId == endpoint.Id, ct);
        var target = Destination(endpoint, message.EventType!, identity.Form);
        if (original is not null && !await StillBoundAsync(original, target, ct))
        {
            return new Preparation.Skip("original_destination_changed");
        }
        var now = clock.GetUtcNow();
        var keys = target is null ? [] : await enrollment.ReadAsync(target, now, ct);
        return keys is null ? new Preparation.Skip("enrollment_unavailable") :
            Sign(endpoint, message, new(target, identity.Id, keys, now));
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

    private static WebHookDestination? Destination(WebHookEndpoint endpoint, string eventName, long form) =>
        endpoint.LegacyGeneration is { } generation
            ? new(new(endpoint.TenantId, eventName, form), endpoint.FormId, WebHookDestinations.Key(endpoint.Url), generation) : null;

    private async Task<bool> StillBoundAsync(ConvertedWebHookBinding original, WebHookDestination? target, CancellationToken ct) =>
        target is not null && original.OwnerFormId == target.OwnerFormId && original.Generation == target.Generation
        && Convert.ToHexStringLower(original.DestinationKey) == target.Key && await enrollment.IsOriginalAsync(target, ct);

    private Preparation.Ready Sign(WebHookEndpoint endpoint, MessageInput message, SigningContext context)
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

    public Task<SendOutcome> SendAsync(PreparedRequest request, CancellationToken ct) =>
        transport.SendAsync((WebHookWireRequest)request, ct);

    private sealed record SigningContext(WebHookDestination? Target, long Id, byte[][] Keys, DateTimeOffset Now);
}
