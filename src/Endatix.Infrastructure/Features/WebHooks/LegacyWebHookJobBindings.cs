using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Endatix.Core.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.WebHooks;

// Older immutable job payloads contain only the outbox id and destination key. Persist the adopted
// owner before transport; the job's unique primary key arbitrates workers racing to adopt it.
[Table("LegacyWebHookJobBindings")]
[PrimaryKey(nameof(TenantId), nameof(JobId))]
internal sealed record LegacyWebHookJobBinding(long TenantId, long JobId, long OutboxMessageId,
    [property: MaxLength(64)] string DestinationKey, long? OwnerFormId, Guid Generation) : ITenantOwned;

internal sealed class LegacyWebHookJobBindings(DbContext db)
{
    internal async Task<bool> ConfirmAsync(LegacyWebHookJobBinding candidate, bool mayAdopt, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction != null || System.Transactions.Transaction.Current != null)
        {
            throw new InvalidOperationException("Legacy webhook binding requires an independently committed write.");
        }
        var existing = await ReadAsync(candidate, ct);
        if (existing != null || !mayAdopt)
        {
            return existing == candidate;
        }

        return await AdoptAsync(candidate, ct);
    }

    private async Task<bool> AdoptAsync(LegacyWebHookJobBinding candidate, CancellationToken ct)
    {
        db.Add(candidate);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(candidate).State = EntityState.Detached;
            var winner = await ReadAsync(candidate, ct);
            if (winner == null)
            {
                throw;
            }
            return winner == candidate;
        }
    }

    private Task<LegacyWebHookJobBinding?> ReadAsync(LegacyWebHookJobBinding candidate, CancellationToken ct) =>
        db.Set<LegacyWebHookJobBinding>().AsNoTracking()
            .SingleOrDefaultAsync(b => b.TenantId == candidate.TenantId && b.JobId == candidate.JobId, ct);
}
