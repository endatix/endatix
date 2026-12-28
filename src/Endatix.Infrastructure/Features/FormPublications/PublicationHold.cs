using System.Globalization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

/// <summary>Holds off new publications of a form until the current transaction ends, for a write that must not meet one.</summary>
internal sealed class PublicationHold(AppDbContext db, ITransactionLock transactionLock)
{
    /// <summary>Takes the form's publication lock. Null when held; otherwise the answer for the caller, because a
    /// publication can still go live or the lock is busy.</summary>
    /// <remarks>A publication takes this lock before the form's rows, so call this before locking them: on SQL Server the
    /// read here can wait for a stage, and a stage can need the form.</remarks>
    internal async Task<Result<T>?> RefusalAsync<T>((long Tenant, long Form) key, CancellationToken ct)
    {
        try
        {
            await transactionLock.AcquireAsync(db.Database, PublicationLock.RequestFor(key), ct);
            return await FindUnfinishedAsync(key, ct) is { } id
                ? Result<T>.Conflict(
                    new ExistingResource(PublicationErrorCodes.IN_PROGRESS, "publicationId", id.ToString(CultureInfo.InvariantCulture)),
                    "This form is being published. Discard the draft once the publication has ended.")
                : null;
        }
        catch (Exception error) when (error is TransactionLockTimeoutException || ProjectedDraftLock.IsRowContention(error.GetBaseException()))
        {
            return Result<T>.Unavailable(DraftErrors.BUSY);
        }
    }

    // A committed publication is live already: discarding to it is what the caller asks for. At most one row matches,
    // because IX_FormPublications_Unfinished is unique.
    private async Task<long?> FindUnfinishedAsync((long Tenant, long Form) key, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer())
        {
            return await db.FormPublications
                .Where(p => p.TenantId == key.Tenant && p.FormId == key.Form && p.Mode == FormPublication.PUBLISH &&
                    p.CompletedAt == null && p.CommittedAt == null && db.Forms.Any(f => f.Id == p.FormId && f.TenantId == p.TenantId))
                .Select(p => (long?)p.Id).SingleOrDefaultAsync(ct);
        }
        // Two statements, as the sweep: joined, the read could hold the publication's row while it waits for the form's,
        // which a stage locks in the other order. sp_executesql scopes SET LOCK_TIMEOUT to this call.
        var rows = await db.Database.SqlQuery<long>($"""
            EXEC sp_executesql N'SET LOCK_TIMEOUT 3000;
            DECLARE @publication bigint=(SELECT Id FROM FormPublications
                WHERE FormId=@form AND TenantId=@tenant AND Mode=''publish'' AND CompletedAt IS NULL AND CommittedAt IS NULL AND IsDeleted=0);
            SELECT @publication AS Value FROM Forms WHERE @publication IS NOT NULL AND Id=@form AND TenantId=@tenant AND IsDeleted=0;',
            N'@form bigint, @tenant bigint', @form={key.Form}, @tenant={key.Tenant};
            """).ToListAsync(ct);
        return rows.Count == 0 ? null : rows.Single();
    }
}
