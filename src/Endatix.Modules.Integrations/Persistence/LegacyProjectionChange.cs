using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed record LegacyProjectionRequest(EndpointOwner Owner, Guid? ObservedVersion, WebHookConfiguration? Replacement)
{
    internal IReadOnlyDictionary<long, long>? ObservedEndpoints { get; init; }
}

internal sealed record LegacyReplacement(LegacyProjectionRequest Request, IWebHookOwner Owner, List<LegacyProjectionDelta> Changes);

// The compatibility writer accepts an intentional replacement only. Callers
// omitting webhook settings leave the projection out of their transaction.
internal sealed class LegacyProjectionChange(IServiceScopeFactory scopes)
{
    internal async Task<Result<bool>> ApplyAsync(LegacyProjectionRequest request, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Owner.TenantId);
        await using var scope = scopes.CreateAsyncScope();
        var edit = scope.ServiceProvider.GetRequiredService<LegacyOwnerEdit>();
        var transaction = scope.ServiceProvider.GetRequiredService<LegacyOwnerTransaction>();
        return await transaction.RunAsync<bool>(request.Owner, async () => await edit.ApplyLockedAsync(request, ct), ct);
    }

    internal static Result Conflict() => Result.Conflict("Webhook settings have changed or cannot represent this edit. Refresh the endpoint configuration.");
}

internal sealed class LegacyOwnerEdit(AppDbContext app, LegacyRowChanges rows)
{
    internal async Task<Result> ApplyLockedAsync(LegacyProjectionRequest request, CancellationToken ct)
    {
        var owner = await ReadOwnerAsync(request.Owner, ct);
        if (owner is null)
        {
            return Result.NotFound("Webhook settings owner not found.");
        }
        if (request.ObservedVersion is { } revision && revision != owner.WebHookVersion)
        {
            return LegacyProjectionChange.Conflict();
        }
        return await CheckReplacementAsync(request, owner, ct);
    }

    private async Task<Result> CheckReplacementAsync(LegacyProjectionRequest request, IWebHookOwner owner, CancellationToken ct)
    {
        var live = await rows.ForOwnerAsync(request.Owner, ct);
        var changes = rows.Differences(owner.WebHookSettings, request.Replacement, live);
        var inheritanceChanges = owner is Form form && (form.WebHookSettingsJson is null) != (request.Replacement is null);
        if (changes.Count == 0 && !inheritanceChanges)
        {
            return Result.Success();
        }
        if (request.ObservedVersion is null && (inheritanceChanges || changes.Any(d => d.Before is not null)))
        {
            return LegacyProjectionChange.Conflict();
        }
        return await ReplaceAsync(new(request, owner, changes), live, ct);
    }

    private async Task<Result> ReplaceAsync(LegacyReplacement edit, List<WebHookEndpoint> live, CancellationToken ct)
    {
        if (!rows.CanApply(edit.Changes, live, edit.Request.ObservedEndpoints))
        {
            return LegacyProjectionChange.Conflict();
        }
        SetDocument(edit.Owner, WithoutCredentials(edit.Request.Replacement));
        await rows.ApplyAsync(edit, live, ct);
        await app.SaveChangesAsync(ct);
        return Result.Success();
    }

    internal async Task<IWebHookOwner?> ReadOwnerAsync(EndpointOwner owner, CancellationToken ct) => owner.FormId is { } form
        ? await app.Forms.AsTracking().SingleOrDefaultAsync(f => f.TenantId == owner.TenantId && f.Id == form, ct)
        : await app.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == owner.TenantId, ct);

    internal static void SetDocument(IWebHookOwner owner, WebHookConfiguration? replacement)
    {
        if (owner is Form form)
        {
            form.UpdateWebHookSettings(replacement);
        }
        else
        {
            ((TenantSettings)owner).UpdateWebHookSettings(replacement ?? new());
        }
    }

    internal static WebHookConfiguration? WithoutCredentials(WebHookConfiguration? replacement) => replacement is null ? null : new()
    {
        Events = replacement.Events.ToDictionary(e => e.Key, e => new WebHookEventConfig
        {
            IsEnabled = e.Value.IsEnabled,
            WebHookEndpoints = e.Value.WebHookEndpoints.Select(endpoint => new WebHookEndpointConfig { Url = endpoint.Url }).ToList()
        })
    };

}

internal sealed class LegacyRowChanges(IntegrationsDbContext db, ImportedEndpoints imported, EndpointHeaders headers)
{
    internal Task<List<WebHookEndpoint>> ForOwnerAsync(EndpointOwner owner, CancellationToken ct) =>
        db.Endpoints.AsTracking().Where(e => e.TenantId == owner.TenantId && e.FormId == owner.FormId).ToListAsync(ct);

    internal List<LegacyProjectionDelta> Differences(WebHookConfiguration before, WebHookConfiguration? after, List<WebHookEndpoint> live) =>
        LegacyProjectionDelta.Between(before, after, entry =>
        {
            var matches = live.Where(e => e.Url == entry.Url).ToArray();
            if (matches is not [var row])
            { return; }
            foreach (var name in entry.Headers.Keys.Except(entry.ExplicitAuthentication).ToArray())
            {
                entry.Headers[name] = new(headers.ForEvent(row.TenantId, row.CustomHeadersCiphertext, name), StringComparer.Ordinal);
            }
        });

    internal bool CanApply(List<LegacyProjectionDelta> changes, List<WebHookEndpoint> live, IReadOnlyDictionary<long, long>? observed)
    {
        // Every representable row write bumps the owner's ETag under this lock.
        // EF also checks the row version observed here when applying each delta.
        return changes.All(change => change.CanApply(live, headers, observed));
    }

    internal async Task ApplyAsync(LegacyReplacement edit, List<WebHookEndpoint> live, CancellationToken ct)
    {
        foreach (var change in edit.Changes)
        {
            if (change.Apply(imported, edit.Owner, live) is { } added)
            {
                db.Endpoints.Add(added);
            }
        }
        await db.SaveChangesAsync(ct);
    }

}
