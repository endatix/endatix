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

[Experimental("ENDATIX0010")]
public sealed class WebHookDestinationManagement(AppDbContext db, ICurrentUserAuthorizationService authorization,
    IDataProtectionProvider protection, TimeProvider clock)
{
    public async Task<Result<SigningReceipt>> EnrollAsync(DestinationSelector selector, string secret, CancellationToken ct)
    {
        var access = await OwnerAsync(selector, ct);
        if (!access.IsSuccess)
        {
            return access.ToErrorResult<SigningReceipt>();
        }
        if (!ValidKey(secret))
        {
            return Result.Invalid(new ValidationError("Provide a base64-encoded 32-byte signing key."));
        }
        return await SaveRotationAsync(Rotate(access.Value, selector, secret), ct);
    }

    private async Task<Result<SigningReceipt>> SaveRotationAsync(SigningReceipt receipt, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Conflict("Webhook settings changed. Check the destination and retry.");
        }
        return receipt;
    }

    private SigningReceipt Rotate(IWebHookOwner owner, DestinationSelector selector, string secret)
    {
        var key = selector.DestinationKey;
        var entry = owner.WebHookSigning.Require(key, owner.WebHookVersion);
        var protector = new WebHookKeyProtection(protection).For(owner.TenantId, selector, entry.Generation);
        if (entry.Current != null && protector.Unprotect(entry.Current) == secret)
        {
            return Receipt(entry);
        }
        owner.UpdateWebHookSigning(key, protector.Protect(secret), clock.GetUtcNow());
        return Receipt(owner.WebHookSigning.Find(key)!);
    }

    public async Task<Result<DeliveryHistory>> HistoryAsync(DestinationSelector selector, CancellationToken ct)
    {
        var access = await OwnerAsync(selector, ct);
        if (!access.IsSuccess)
        {
            return access.ToErrorResult<DeliveryHistory>();
        }
        var generation = access.Value.WebHookSigning.Require(selector.DestinationKey, access.Value.WebHookVersion).Generation;
        var tenantId = access.Value.TenantId;
        var rows = db.WebHookAttempts.AsNoTracking().Where(r => r.TenantId == tenantId && r.OwnerFormId == selector.FormId
            && r.DestinationKey == selector.DestinationKey && r.Generation == generation);
        var items = await rows.OrderByDescending(r => r.Id).Take(50)
            .Select(r => new DeliveryAttempt(r.HookId, r.EventName, r.Started, r.Outcome,
                rows.Count(a => a.HookId == r.HookId && a.Id <= r.Id), r.LatencyMs, r.StatusCode)
            { SigningState = r.SigningState }).ToListAsync(ct);
        return new DeliveryHistory(items);
    }

    private async Task<Result<IWebHookOwner>> OwnerAsync(DestinationSelector selector, CancellationToken ct)
    {
        var caller = await authorization.GetAuthorizationDataAsync(ct);
        var permission = selector.FormId.HasValue ? Actions.Forms.Edit : Actions.Tenant.ManageSettings;
        if (!caller.IsSuccess || caller.Value.TenantId <= 0 || !caller.Value.HasPermission(permission))
        {
            return Result.Forbidden();
        }
        var tenantId = caller.Value.TenantId;
        IWebHookOwner? owner = selector.FormId is { } id
            ? await db.Forms.AsTracking().SingleOrDefaultAsync(f => f.Id == id && f.TenantId == tenantId, ct)
            : await db.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == tenantId, ct);
        if (owner == null || !Contains(owner, selector))
        {
            return Result.NotFound("Webhook destination not found on this owner.");
        }
        return Result.Success(owner);
    }

    private static bool Contains(IWebHookOwner owner, DestinationSelector selector) =>
        owner.WebHookSettings.Events.Values.SelectMany(e => e?.WebHookEndpoints ?? [])
            .Any(e => !string.IsNullOrWhiteSpace(e?.Url) && WebHookEndpointKey.Of(e.Url) == selector.DestinationKey);

    private static SigningReceipt Receipt(WebHookSigningEntry entry) => new(entry.Previous == null ? null : entry.PreviousUntil);

    private static bool ValidKey(string secret) => secret is { Length: 44 }
        && Convert.TryFromBase64String(secret, new byte[32], out var length) && length == 32
        && Convert.ToBase64String(Convert.FromBase64String(secret)) == secret;
}
