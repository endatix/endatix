using System.ComponentModel.DataAnnotations;
using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;

namespace Endatix.Infrastructure.Features.WebHooks;

internal sealed class WebHookKeyProtection(IDataProtectionProvider provider)
{
    internal IDataProtector For(long tenantId, DestinationSelector selector, Guid generation) => provider.CreateProtector(
        "Endatix.WebHookSigning.v1", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{tenantId}:{selector.FormId}:{selector.DestinationKey}:{generation}"));
}

internal sealed class WebHookAttemptStore(WebHookEventConfigReader reader, WebHookKeyProtection protection, AppDbContext db)
    : IWebHookAttemptStore
{
    public async Task<byte[][]> KeysAsync(WebHookAttempt attempt, DateTimeOffset now, CancellationToken ct)
    {
        var target = attempt.Destination;
        var resolved = await reader.ResolveAsync(target.Lookup, ct);
        if (resolved.SelectDestination(target.Key).InactiveOutcome != null || resolved.Bind(target.Key) != target)
        {
            throw new InvalidOperationException("Webhook destination is no longer available.");
        }

        var protector = protection.For(target.Lookup.TenantId, new(target.Key, target.OwnerFormId), target.Generation);
        return resolved.Entry(target.Key).KeysAt(now).Select(key => Convert.FromBase64String(protector.Unprotect(key))).ToArray();
    }

    public async Task RecordAsync(WebHookAttempt attempt, WebHookAttemptResult result, CancellationToken ct)
    {
        db.WebHookAttempts.Add(WebHookAttemptRow.From(attempt, result));
        await db.SaveChangesAsync(ct);
    }
}

internal sealed class WebHookAttemptRow : ITenantOwned
{
    public long Id { get; init; }
    public long TenantId { get; private set; }
    public long? OwnerFormId { get; private set; }
    [MaxLength(64)]
    public required string DestinationKey { get; init; }
    public Guid Generation { get; private set; }
    public long HookId { get; private set; }
    [MaxLength(64)]
    public required string EventName { get; init; }
    public DateTimeOffset Started { get; private set; }
    public long LatencyMs { get; private set; }
    [MaxLength(16)]
    public required string Outcome { get; init; }
    public int? StatusCode { get; private set; }
    [MaxLength(16)]
    public required string SigningState { get; init; }

    internal static WebHookAttemptRow From(WebHookAttempt attempt, WebHookAttemptResult result) => new()
    {
        TenantId = attempt.Destination.Lookup.TenantId,
        OwnerFormId = attempt.Destination.OwnerFormId,
        DestinationKey = attempt.Destination.Key,
        Generation = attempt.Destination.Generation,
        HookId = attempt.HookId,
        EventName = attempt.Destination.Lookup.EventName,
        Started = result.Started,
        LatencyMs = result.Milliseconds,
        Outcome = result.Outcome,
        StatusCode = result.StatusCode,
        SigningState = result.SigningState
    };
}
