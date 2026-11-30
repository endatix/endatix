using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Integrations.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations;

internal sealed record EndpointInput(string? Name, string Url, string[] Events, Dictionary<string, string>? CustomHeaders);
internal sealed record EndpointAddress(long? FormId, long Id, long Version);

internal sealed class EndpointManagement(IntegrationsDbContext db, EndpointAccess access, EndpointConfiguration config,
    ISecretProtector secrets, TimeProvider clock)
{
    public async Task<Result<Paged<EndpointDetails>>> ListAsync(long? formId, PageRequest page, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(formId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<Paged<EndpointDetails>>();
        }
        var query = db.Endpoints.AsNoTracking().Where(e => e.TenantId == caller.Value.TenantId && e.FormId == formId);
        var total = await query.CountAsync(ct);
        var window = page.ForTotal(total);
        var rows = await query.OrderBy(e => e.Id).Skip(window.Skip).Take(page.PageSize).ToListAsync(ct);
        return Paged<EndpointDetails>.FromPage(window.Page, page.PageSize, total, rows.Select(config.Details).ToArray());
    }

    public async Task<Result<EndpointSecretReceipt>> CreateAsync(long? formId, EndpointInput input, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(formId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<EndpointSecretReceipt>();
        }
        var endpoint = new WebHookEndpoint(caller.Value.TenantId, formId, input.Url);
        if (config.Apply(endpoint, input) is { } error)
        {
            return Result.Invalid(new ValidationError(error));
        }
        endpoint.Initialize(caller.Value.LocalUserId, clock.GetUtcNow());
        var key = endpoint.IssueSecret(secrets, clock.GetUtcNow());
        db.Endpoints.Add(endpoint);
        await db.SaveChangesAsync(ct);
        return Result<EndpointSecretReceipt>.Created(new(config.Details(endpoint), key, null));
    }

    public Task<Result<EndpointDetails>> EditAsync(EndpointAddress address, EndpointInput input, CancellationToken ct) =>
        ChangeAsync<EndpointDetails>(address, e =>
        {
            if (config.ConflictsWithLegacy(e, input))
            {
                return Result.Conflict(LegacySettingsOverlap.CONFLICT);
            }

            return config.Apply(e, input) is { } error ? Result.Invalid(new ValidationError(error)) : ChangedDetails(e);
        }, ct);

    public Task<Result<EndpointDetails>> SetEnabledAsync(EndpointAddress address, bool enabled, CancellationToken ct) =>
        ChangeAsync<EndpointDetails>(address, e =>
        {
            if (LegacySettingsOverlap.OwnsConfiguration(e))
            {
                return Result.Conflict(LegacySettingsOverlap.CONFLICT);
            }

            if (enabled)
            {
                e.Enable();
            }
            else
            {
                e.Disable(clock.GetUtcNow(), "manual");
            }

            return ChangedDetails(e);
        }, ct);

    public Task<Result<EndpointDetails>> DeleteAsync(EndpointAddress address, CancellationToken ct) =>
        ChangeAsync<EndpointDetails>(address, e =>
        {
            if (LegacySettingsOverlap.OwnsConfiguration(e))
            {
                return Result.Conflict(LegacySettingsOverlap.CONFLICT);
            }

            e.Delete(clock.GetUtcNow());
            return ChangedDetails(e);
        }, ct);

    public Task<Result<EndpointSecretReceipt>> RotateAsync(EndpointAddress address, CancellationToken ct) =>
        ChangeAsync<EndpointSecretReceipt>(address, e =>
        {
            var key = e.IssueSecret(secrets, clock.GetUtcNow());
            return new EndpointSecretReceipt(ChangedDetails(e), key, e.PreviousSecretExpiresAt);
        }, ct);

    private EndpointDetails ChangedDetails(WebHookEndpoint endpoint)
    {
        endpoint.Modified(clock.GetUtcNow());
        return config.Details(endpoint);
    }

    private async Task<Result<T>> ChangeAsync<T>(EndpointAddress address, Func<WebHookEndpoint, Result<T>> change, CancellationToken ct)
    {
        var row = await FindForEditAsync(address, ct);
        if (!row.IsSuccess)
        {
            return row.ToErrorResult<T>();
        }
        var result = change(row.Value);
        return result.IsSuccess ? await SaveAsync(result, ct) : result;
    }

    private async Task<Result<WebHookEndpoint>> FindForEditAsync(EndpointAddress address, CancellationToken ct)
    {
        var caller = await access.ForOwnerAsync(address.FormId, ct);
        if (!caller.IsSuccess)
        {
            return caller.ToErrorResult<WebHookEndpoint>();
        }

        var row = await db.Endpoints.SingleOrDefaultAsync(e => e.Id == address.Id && e.TenantId == caller.Value.TenantId
            && e.FormId == address.FormId, ct);
        if (row is null)
        {
            return Result.NotFound("Webhook endpoint not found.");
        }

        return row.Version == address.Version ? row : Result.Conflict("The webhook endpoint has changed.");
    }

    private async Task<Result<T>> SaveAsync<T>(Result<T> result, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Conflict("The webhook endpoint has changed.");
        }
    }
}
