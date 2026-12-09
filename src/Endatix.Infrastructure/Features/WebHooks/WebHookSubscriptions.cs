using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>A configured destination's membership in one event.</summary>
/// <param name="EventName">Snake-case event name.</param>
/// <param name="DestinationKey">Opaque selector for this destination.</param>
/// <param name="IsEnabled">Whether delivery is enabled for this event.</param>
[Experimental("ENDATIX0010")]
public sealed record SubscriptionItem(string EventName, string DestinationKey, bool IsEnabled);
/// <summary>Memberships on the configuration owner effective for this request.</summary>
/// <param name="Scope">Form or tenant.</param>
/// <param name="Items">Visible memberships without destination addresses or authentication.</param>
[Experimental("ENDATIX0010")]
public sealed record SubscriptionList(string Scope, IReadOnlyList<SubscriptionItem> Items)
{
    /// <summary>The strong ETag for this snapshot.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid WebHookVersion { get; init; }
}
/// <summary>Result of a single membership operation.</summary>
/// <param name="Scope">Form or tenant.</param>
/// <param name="DestinationKey">Selector for enrollment, testing and delivery history.</param>
/// <param name="Changed">Whether this operation changed the configured memberships.</param>
[Experimental("ENDATIX0010")]
public sealed record SubscriptionReceipt(string Scope, string DestinationKey, bool Changed)
{
    /// <summary>The committed owner revision.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid WebHookVersion { get; init; }
}

/// <summary>Authorizes and persists membership changes against the owner's webhook concurrency token.</summary>
[Experimental("ENDATIX0010")]
public sealed class WebHookSubscriptions(AppDbContext db, ICurrentUserAuthorizationService authorization, IWebHookMembershipWriter? writer)
{
    /// <summary>Uses the settings-backed membership writer on a legacy host.</summary>
    public WebHookSubscriptions(AppDbContext db, ICurrentUserAuthorizationService authorization) : this(db, authorization, null) { }
    /// <summary>Resolves a form's overrides or its tenant's defaults and lists visible destinations.</summary>
    public async Task<Result<SubscriptionList>> ListAsync(long? formId, CancellationToken ct)
    {
        var access = await OwnerAsync(formId, Actions.Forms.View, ct);
        if (!access.IsSuccess)
        {
            return access.ToErrorResult<SubscriptionList>();
        }
        var settings = WebHookSubscription.ReadSettings(access.Value);
        return settings.IsSuccess ? new SubscriptionList(Scope(access.Value), Items(settings.Value).ToArray()) { WebHookVersion = access.Value.WebHookVersion }
            : settings.ToErrorResult<SubscriptionList>();
    }

    private static IEnumerable<SubscriptionItem> Items(WebHookConfiguration settings)
    {
        foreach (var (settingsKey, operation) in WebHookOperation.BySettingsKey.OrderBy(p => p.Value.EventName))
        {
            if (!LegacyWebHookSettingsKeys.TryGetEventConfig(settings, settingsKey, out var entry) || entry is null)
            {
                continue;
            }
            foreach (var endpoint in entry.WebHookEndpoints.Where(e => !string.IsNullOrWhiteSpace(e?.Url)))
            {
                yield return new(operation.EventName, WebHookDestinations.Key(endpoint.Url), entry.IsEnabled);
            }
        }
    }

    private async Task<Result<SubscriptionReceipt>> ChangeLegacyAsync(long? formId, WebHookSubscription change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var access = await ChangeOwnerAsync(formId, ct);
            if (!access.IsSuccess)
            {
                return access.ToErrorResult<SubscriptionReceipt>();
            }
            try
            {
                return await SaveAsync(access.Value, change, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(access.Value).State = EntityState.Detached;
            }
        }
        return Result.Conflict("Webhook settings changed concurrently. Retry the subscription change.");
    }

    /// <summary>Reapplies a single membership change on a fresh owner after a concurrent legacy update.</summary>
    public Task<Result<SubscriptionReceipt>> ChangeAsync(long? formId, WebHookSubscription change, CancellationToken ct) =>
        ChangeAsync(new(formId, change, default), ct);

    /// <summary>Applies one explicit membership edit and its caller-supplied precondition.</summary>
    public async Task<Result<SubscriptionReceipt>> ChangeAsync(WebHookMembershipEdit edit, CancellationToken ct)
    {
        if (writer is null || !await writer.UsesRowsAsync(ct))
        {
            return await ChangeLegacyAsync(edit.FormId, edit.Change, ct);
        }
        var access = await ChangeOwnerAsync(edit.FormId, ct);
        if (!access.IsSuccess)
        {
            return access.ToErrorResult<SubscriptionReceipt>();
        }
        db.Entry(access.Value).State = EntityState.Detached;
        return await writer.ChangeAsync(new(access.Value.TenantId, edit.FormId, edit.Condition), edit.Change, ct);
    }

    private static string Scope(IWebHookOwner owner) => owner is Form ? "form" : "tenant";

    private async Task<Result<IWebHookOwner>> ChangeOwnerAsync(long? formId, CancellationToken ct)
    {
        var access = await OwnerAsync(formId, Actions.Forms.Edit, ct);
        return access.IsSuccess && formId.HasValue && access.Value is TenantSettings
            ? Result.Conflict("This form inherits its subscriptions. Change the tenant owner explicitly.") : access;
    }

    private async Task<Result<SubscriptionReceipt>> SaveAsync(IWebHookOwner owner, WebHookSubscription change, CancellationToken ct)
    {
        var applied = change.Apply(owner);
        if (!applied.IsSuccess)
        {
            return applied.ToErrorResult<SubscriptionReceipt>();
        }
        await db.SaveChangesAsync(ct);
        return new SubscriptionReceipt(Scope(owner), change.DestinationKey, applied.Value) { WebHookVersion = owner.WebHookVersion };
    }

    private async Task<Result<IWebHookOwner>> OwnerAsync(long? formId, string formPermission, CancellationToken ct)
    {
        var caller = await authorization.GetAuthorizationDataAsync(ct);
        if (!caller.IsSuccess || caller.Value.TenantId <= 0 || (formId.HasValue && !caller.Value.HasPermission(formPermission)))
        {
            return Result.Forbidden();
        }
        if (formId is null)
        {
            return await TenantOwnerAsync(caller.Value, ct);
        }
        var tenantId = caller.Value.TenantId;
        var form = await db.Forms.AsTracking().SingleOrDefaultAsync(f => f.Id == formId && f.TenantId == tenantId, ct);
        if (form is null)
        {
            return Result.NotFound("Form not found.");
        }
        return string.IsNullOrEmpty(form.WebHookSettingsJson)
            ? await TenantOwnerAsync(caller.Value, ct) : Result.Success<IWebHookOwner>(form);
    }

    private async Task<Result<IWebHookOwner>> TenantOwnerAsync(AuthorizationData caller, CancellationToken ct)
    {
        if (!caller.HasPermission(Actions.Tenant.ManageSettings))
        {
            return Result.Forbidden();
        }
        var tenant = await db.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == caller.TenantId, ct);
        return tenant is null ? Result.NotFound("Tenant settings not found.") : Result.Success<IWebHookOwner>(tenant);
    }
}
