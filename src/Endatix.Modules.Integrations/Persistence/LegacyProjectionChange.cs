using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed record LegacyProjectionRequest(EndpointOwner Owner, Guid? ObservedVersion, WebHookConfiguration? Replacement)
{
    internal IReadOnlyDictionary<long, long> ObservedEndpoints { get; init; } = new Dictionary<long, long>();
}

// The compatibility writer accepts an intentional replacement only. Callers
// omitting webhook settings leave the projection out of their transaction.
internal sealed class LegacyProjectionChange(IServiceScopeFactory scopes)
{
    internal async Task<Result> ApplyAsync(LegacyProjectionRequest request, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Owner.TenantId);
        await using var scope = scopes.CreateAsyncScope();
        var edit = scope.ServiceProvider.GetRequiredService<LegacyOwnerEdit>();
        var transaction = scope.ServiceProvider.GetRequiredService<LegacyOwnerTransaction>();
        return await transaction.RunAsync(request.Owner, () => edit.ApplyLockedAsync(request, ct), ct);
    }

    internal static Result Conflict() => Result.Conflict("Webhook settings have changed or cannot represent this edit. Refresh the endpoint configuration.");
}

internal sealed class LegacyOwnerEdit(IntegrationsDbContext db, AppDbContext app, ImportedEndpoints imported, EndpointHeaders headers)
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

    private Task<Result> CheckReplacementAsync(LegacyProjectionRequest request, IWebHookOwner owner, CancellationToken ct)
    {
        var changes = LegacyProjectionDelta.Between(owner.WebHookSettings, request.Replacement);
        var inheritanceChanges = owner is Form form && (form.WebHookSettingsJson is null) != (request.Replacement is null);
        if (changes.Count == 0 && !inheritanceChanges)
        {
            return Task.FromResult(Result.Success());
        }
        if (request.ObservedVersion is null && (inheritanceChanges || changes.Any(d => d.Before is not null)))
        {
            return Task.FromResult(LegacyProjectionChange.Conflict());
        }
        return ReplaceAsync(new(request, owner, changes), ct);
    }

    private sealed record Replacement(LegacyProjectionRequest Request, IWebHookOwner Owner, List<LegacyProjectionDelta> Changes);

    private async Task<Result> ReplaceAsync(Replacement edit, CancellationToken ct)
    {
        var live = await EndpointsAsync(edit.Request.Owner, ct);
        if (edit.Changes.Any(change => !change.CanApply(live, headers, edit.Request.ObservedEndpoints)))
        {
            return LegacyProjectionChange.Conflict();
        }
        SetDocument(edit.Owner, edit.Request.Replacement);
        foreach (var change in edit.Changes)
        {
            if (change.Apply(imported, edit.Owner, live) is { } added)
            {
                db.Endpoints.Add(added);
            }
        }
        await app.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    private Task<List<WebHookEndpoint>> EndpointsAsync(EndpointOwner owner, CancellationToken ct) =>
        db.Endpoints.AsTracking().Where(e => e.TenantId == owner.TenantId && e.FormId == owner.FormId).ToListAsync(ct);

    private async Task<IWebHookOwner?> ReadOwnerAsync(EndpointOwner owner, CancellationToken ct) => owner.FormId is { } form
        ? await app.Forms.AsTracking().SingleOrDefaultAsync(f => f.TenantId == owner.TenantId && f.Id == form, ct)
        : await app.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == owner.TenantId, ct);

    private static void SetDocument(IWebHookOwner owner, WebHookConfiguration? replacement)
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

}
