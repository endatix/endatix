using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Multitenancy;

internal sealed class TenantDraftReviewPolicy(AppDbContext db, ITenantContext tenant)
{
    internal async Task<Result> CheckAsync(long tenantId, CancellationToken ct)
    {
        if (tenantId <= 0 || tenantId != tenant.TenantId)
        {
            return Result.Forbidden();
        }
        if (db.Database.IsNpgsql())
        {
            // PostgreSQL SERIALIZABLE readers do not block writers. Hold the same tenant row as a mode update,
            // even when settings do not exist. A switch newer than our snapshot causes a serialization retry.
            _ = await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Tenants" WHERE "Id" = {tenantId} FOR SHARE""", ct);
        }
        var policy = await db.Set<Tenant>().Where(t => t.Id == tenantId && !t.IsDeleted)
            .Select(t => new { Mode = t.Settings == null ? null : t.Settings.DraftReviewMode }).SingleOrDefaultAsync(ct);
        return policy is null ? Result.Forbidden() : DraftReviewPolicy.ForKnownTenant(policy.Mode);
    }

    internal async Task<Result> EnsureSettingsAsync(CancellationToken ct)
    {
        var id = tenant.TenantId;
        if (id <= 0 || !await HoldOwnerAsync(id, ct))
        {
            return Result.NotFound("Tenant not found.");
        }
        if (!await db.TenantSettings.AnyAsync(s => s.TenantId == id, ct))
        {
            _ = db.TenantSettings.Add(new TenantSettings(id));
            _ = await db.SaveChangesAsync(ct);
        }
        return Result.Success();
    }

    private Task<bool> HoldOwnerAsync(long id, CancellationToken ct)
    {
        var owners = db.Set<Tenant>().Where(t => t.Id == id && !t.IsDeleted);
        return db.Database.IsNpgsql() ? MarkPolicyWriteAsync(owners, ct) : owners.AnyAsync(ct);
    }

    private static async Task<bool> MarkPolicyWriteAsync(IQueryable<Tenant> owners, CancellationToken ct) =>
        // Bump the PostgreSQL tuple version without changing the tenant's business data. FOR UPDATE alone
        // would let an older serializable snapshot see an absent settings row after a concurrent first insert.
        await owners.ExecuteUpdateAsync(update => update.SetProperty(t => t.ModifiedAt, t => t.ModifiedAt), ct) == 1;
}
