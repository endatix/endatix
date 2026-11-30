using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.WebHooks;

[Experimental("ENDATIX0010")]
public sealed record DestinationSelector(string DestinationKey, long? FormId);
[Experimental("ENDATIX0010")]
public sealed record SigningReceipt(DateTimeOffset? PreviousValidUntil);

/// <summary>Transport metadata for one recorded webhook attempt.</summary>
/// <param name="HookId">The message id shared by retries.</param>
/// <param name="EventName">The webhook event on the wire.</param>
/// <param name="Started">UTC start of the attempt.</param>
/// <param name="Outcome">Local delivery outcome.</param>
/// <param name="Attempt">Ordinal among persisted receipts for the same hook and destination.</param>
/// <param name="LatencyMs">Elapsed transport time in milliseconds.</param>
/// <param name="StatusCode">HTTP response status, if received.</param>
[Experimental("ENDATIX0010")]
public sealed record DeliveryAttempt(long HookId, string EventName, DateTimeOffset Started, string Outcome, int Attempt, long LatencyMs, int? StatusCode)
{
    /// <summary>Signed or unsigned when confirmed, notSent for a refusal, otherwise unknown.</summary>
    public string SigningState { get; init; } = "unknown";
}
[Experimental("ENDATIX0010")]
public sealed record DeliveryHistory(IReadOnlyList<DeliveryAttempt> Items);

/// <summary>Rotates enrollment keys and reads transport history on the explicitly selected owner.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookDestinationManagement
{
    private readonly AppDbContext _db;
    private readonly WebHookOwnerAccess _access;
    private readonly WebHookEnrollmentKeys _keys;

    /// <summary>Uses the legacy owner's persisted enrollment and receipts.</summary>
    public WebHookDestinationManagement(AppDbContext db, ICurrentUserAuthorizationService authorization, IDataProtectionProvider protection, TimeProvider clock)
        : this(db, new(db, authorization, null), new(new(protection), clock)) { }

    internal WebHookDestinationManagement(AppDbContext db, WebHookOwnerAccess access, WebHookEnrollmentKeys keys)
    {
        _db = db;
        _access = access;
        _keys = keys;
    }

    /// <summary>Enrolls or rotates the key without returning its value.</summary>
    public Task<Result<SigningReceipt>> EnrollAsync(DestinationSelector selector, string secret, CancellationToken ct) =>
        _access.WithOwnerAsync<SigningReceipt>(selector, owner => WebHookEnrollmentKeys.ValidKey(secret)
            ? SaveRotationAsync(_keys.Rotate(owner, selector, secret), ct)
            : Task.FromResult<Result<SigningReceipt>>(Result.Invalid(new ValidationError("Provide a base64-encoded 32-byte signing key."))), ct);

    private async Task<Result<SigningReceipt>> SaveRotationAsync(SigningReceipt receipt, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Conflict("Webhook settings changed. Check the destination and retry.");
        }
        return receipt;
    }

    /// <summary>Returns receipts for this owner, destination and current generation.</summary>
    public Task<Result<DeliveryHistory>> HistoryAsync(DestinationSelector selector, CancellationToken ct) =>
        _access.WithOwnerAsync(selector, owner => ReadHistoryAsync(owner, selector, ct), ct);

    private async Task<Result<DeliveryHistory>> ReadHistoryAsync(IWebHookOwner owner, DestinationSelector selector, CancellationToken ct)
    {
        var generation = owner.WebHookSigning.Require(selector.DestinationKey, owner.WebHookVersion).Generation;
        var tenantId = owner.TenantId;
        var rows = _db.WebHookAttempts.AsNoTracking().Where(r => r.TenantId == tenantId && r.OwnerFormId == selector.FormId
            && r.DestinationKey == selector.DestinationKey && r.Generation == generation);
        var items = await rows.OrderByDescending(r => r.Id).Take(50)
            .Select(r => new DeliveryAttempt(r.HookId, r.EventName, r.Started, r.Outcome,
                rows.Count(a => a.HookId == r.HookId && a.Id <= r.Id), r.LatencyMs, r.StatusCode)
            { SigningState = r.SigningState }).ToListAsync(ct);
        return new DeliveryHistory(items);
    }

}

internal sealed record OwnedWebHookSelector(long TenantId, DestinationSelector Destination);

internal interface IRowWebHookOwners : Endatix.Core.Features.WebHooks.IWebHookRowAuthority
{
    Task<Result<T>> WithOwnerAsync<T>(OwnedWebHookSelector address, Func<IWebHookOwner, Task<Result<T>>> action, CancellationToken ct);
}

internal sealed class WebHookOwnerAccess(AppDbContext db, ICurrentUserAuthorizationService authorization, IRowWebHookOwners? rows = null)
{
    internal async Task<Result<T>> WithOwnerAsync<T>(DestinationSelector selector, Func<IWebHookOwner, Task<Result<T>>> action, CancellationToken ct)
    {
        var caller = await authorization.GetAuthorizationDataAsync(ct);
        var permission = selector.FormId.HasValue ? Actions.Forms.Edit : Actions.Tenant.ManageSettings;
        if (!caller.IsSuccess || caller.Value.TenantId <= 0 || !caller.Value.HasPermission(permission))
        {
            return Result.Forbidden();
        }
        var tenantId = caller.Value.TenantId;
        if (rows is not null && await rows.UsesRowsAsync(ct))
        {
            return await rows.WithOwnerAsync(new(tenantId, selector), action, ct);
        }
        var owner = await LegacyOwnerAsync(tenantId, selector, ct);
        return owner is null || !Contains(owner, selector)
            ? Result.NotFound("Webhook destination not found on this owner.") : await action(owner);
    }

    private async Task<IWebHookOwner?> LegacyOwnerAsync(long tenantId, DestinationSelector selector, CancellationToken ct) =>
        selector.FormId is { } id
            ? await db.Forms.AsTracking().SingleOrDefaultAsync(f => f.Id == id && f.TenantId == tenantId, ct)
            : await db.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == tenantId, ct);

    private static bool Contains(IWebHookOwner owner, DestinationSelector selector) =>
        owner.WebHookSettings.Events.Values.SelectMany(e => e?.WebHookEndpoints ?? [])
            .Any(e => !string.IsNullOrWhiteSpace(e?.Url) && WebHookEndpointKey.Of(e.Url) == selector.DestinationKey);

}

internal sealed class WebHookEnrollmentKeys(WebHookKeyProtection protection, TimeProvider clock)
{
    internal SigningReceipt Rotate(IWebHookOwner owner, DestinationSelector selector, string secret)
    {
        var key = selector.DestinationKey;
        var entry = owner.WebHookSigning.Require(key, owner.WebHookVersion);
        var protector = protection.For(owner.TenantId, selector, entry.Generation);
        if (entry.Current != null && protector.Unprotect(entry.Current) == secret)
        {
            return Receipt(entry);
        }
        owner.UpdateWebHookSigning(key, protector.Protect(secret), clock.GetUtcNow());
        return Receipt(owner.WebHookSigning.Find(key)!);
    }

    private static SigningReceipt Receipt(WebHookSigningEntry entry) => new(entry.Previous == null ? null : entry.PreviousUntil);

    internal static bool ValidKey(string secret) => secret is { Length: 44 }
        && Convert.TryFromBase64String(secret, new byte[32], out var length) && length == 32
        && Convert.ToBase64String(Convert.FromBase64String(secret)) == secret;
}
