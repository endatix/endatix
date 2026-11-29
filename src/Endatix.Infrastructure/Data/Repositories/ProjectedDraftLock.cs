using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Endatix.Infrastructure.Data.Repositories;

internal static class ProjectedDraftLock
{
    internal const string BUSY = "This form's draft is busy or being upgraded. Retry shortly.";

    internal static Task<bool> TryAcquireAsync(AppDbContext db, (long Tenant, long Form) key, CancellationToken ct) =>
        TryLockAsync(() => AcquireAsync(db, key, ct));

    // A definition insert checks the form FK before changing the live pointer.
    // Reserve that parent first, before a locking read touches its definition range.
    internal static Task<bool> TryReserveSqlServerReadAsync(AppDbContext db, (long Tenant, long Form) key, CancellationToken ct) =>
        TryLockAsync(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC sp_executesql N'SET LOCK_TIMEOUT 3000;
            SELECT f.Id FROM Forms f WITH (XLOCK, FORCESEEK, INDEX(PK_Forms))
            WHERE f.Id=@form AND f.TenantId=@tenant AND f.IsDeleted=0;',
            N'@form bigint, @tenant bigint', @form={key.Form}, @tenant={key.Tenant};
            """, ct));

    internal static Task<bool> TryAcquireForInlinePublicationAsync(AppDbContext db, (long Tenant, long Form) key, CancellationToken ct) =>
        TryLockAsync(async () =>
        {
            // A serializable comparison reads Forms before FormDrafts. Reserve the live
            // write before saving the draft: promoting a U lock to X afterwards can
            // deadlock with that reader while it waits for the newly written draft.
            if (db.Database.IsSqlServer())
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    EXEC sp_executesql N'SET LOCK_TIMEOUT 3000;
                    SELECT Id FROM Forms WITH (XLOCK, INDEX(PK_Forms)) WHERE Id=@form AND TenantId=@tenant;',
                    N'@form bigint, @tenant bigint', @form={key.Form}, @tenant={key.Tenant};
                    """, ct);
            }
            await AcquireAsync(db, key, ct);
        });

    private static async Task<bool> TryLockAsync(Func<Task> acquire)
    {
        try
        {
            await acquire();
            return true;
        }
        catch (Exception ex) when (IsRowContention(ex))
        {
            return false;
        }
    }

    internal static bool IsRowContention(Exception ex) =>
        ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable } or SqlException { Number: 1222 };

    // Legacy by-ID writes don't lock Forms. Hold both the actual pointer and target.
    // sp_executesql scopes SET LOCK_TIMEOUT to this call while the transaction keeps its locks.
    private static Task<int> AcquireAsync(AppDbContext db, (long Tenant, long Form) key, CancellationToken ct) =>
        db.Database.IsSqlServer()
            ? db.Database.ExecuteSqlInterpolatedAsync($"""
                EXEC sp_executesql N'SET LOCK_TIMEOUT 3000;
                SELECT Id FROM Forms WITH (UPDLOCK, INDEX(PK_Forms)) WHERE Id=@form AND TenantId=@tenant;
                SELECT d.Id FROM FormDefinitions d WITH (UPDLOCK, FORCESEEK, INDEX(PK_FormDefinitions))
                JOIN Forms f ON f.ActiveDefinitionId=d.Id WHERE f.Id=@form AND f.TenantId=@tenant AND d.TenantId=@tenant;',
                N'@form bigint, @tenant bigint', @form={key.Form}, @tenant={key.Tenant};
                """, ct)
            : db.Database.ExecuteSqlInterpolatedAsync($"""
                SET LOCAL lock_timeout = '3s';
                SELECT "Id" FROM "Forms" WHERE "Id"={key.Form} AND "TenantId"={key.Tenant} FOR UPDATE;
                SELECT d."Id" FROM "FormDefinitions" d JOIN "Forms" f ON f."ActiveDefinitionId"=d."Id"
                WHERE f."Id"={key.Form} AND f."TenantId"={key.Tenant} AND d."TenantId"={key.Tenant} FOR UPDATE OF d;
                SET LOCAL lock_timeout TO DEFAULT;
                """, ct);
}
