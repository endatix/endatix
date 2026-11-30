using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class RowWebHookTest(IntegrationsDbContext db, IIdGenerator<long> ids, WebHookTestPost post) : IRowWebHookTest
{
    public Task<bool> UsesRowsAsync(CancellationToken ct) => db.Set<WebHookAuthority>().AnyAsync(ct);

    public async Task<Result<WebHookTestResult>> TestAsync(long tenantId, WebHookTestTarget target, CancellationToken ct)
    {
        var sample = WebHookCatalogue.Events.SingleOrDefault(e => e.EventName == target.EventName);
        if (tenantId <= 0 || sample is null)
        {
            return Result.NotFound("Webhook event not found.");
        }
        var endpoints = await db.Endpoints.AsNoTracking().Where(e => e.TenantId == tenantId && e.FormId == target.FormId).ToListAsync(ct);
        var matches = endpoints.Where(e => WebHookDestinations.Key(e.Url) == target.DestinationKey).ToList();
        if (matches.Count != 1)
        {
            return matches.Count == 0 ? Result.NotFound("Webhook destination not found on this owner.") : LegacyProjectionChange.Conflict();
        }
        var row = matches[0];
        var outcome = row.SubscribesTo(sample.EventName)
            ? await post.SendAsync(row, Message(sample, ids.CreateId(), row), ct) : "disabled";
        return new WebHookTestResult(row.FormId.HasValue ? "form" : "tenant", target.DestinationKey, outcome);
    }

    private static MessageInput Message(WebHookEventDescription sample, long id, WebHookEndpoint endpoint)
    {
        var body = JsonNode.Parse(sample.Sample.GetRawText())!;
        var key = id.ToString(CultureInfo.InvariantCulture);
        body["id"] = key;
        var payload = body["payload"]!;
        payload["tenantId"] = endpoint.TenantId.ToString(CultureInfo.InvariantCulture);
        if (endpoint.FormId is { } form)
        {
            payload["formId"] = form.ToString(CultureInfo.InvariantCulture);
        }
        return new($"test:{key}", sample.EventName, "application/json", body.ToJsonString(), DateTimeOffset.UtcNow);
    }
}

internal sealed class WebHookTestPost(WebHookRequestPreparation preparation, WebHookTransport transport)
{
    internal async Task<string> SendAsync(WebHookEndpoint row, MessageInput message, CancellationToken ct)
    {
        try
        {
            var result = await preparation.PrepareEndpointAsync(row, message, ct);
            if (result is not Preparation.Ready { Request: WebHookWireRequest wire })
            {
                return "failed";
            }
            return Outcome(await transport.SendAsync(wire, ct));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return "failed";
        }
    }

    private static string Outcome(SendOutcome sent) => sent switch
    {
        SendOutcome.Sent => "delivered",
        SendOutcome.Failed { Code: "address_refused" } => "refused",
        _ => "failed"
    };
}
