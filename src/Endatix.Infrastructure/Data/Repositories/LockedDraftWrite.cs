using System.Data.Common;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed class LockedDraftWrite(AppDbContext db, IServiceProvider services, IUniqueConstraintViolationChecker unique) : ILockedDraftWrite
{
    private const string COMMIT_UNKNOWN = "The draft write could not be confirmed. Reload the draft before retrying.";

    public Task<Result<DraftResponse>> ExecuteAsync((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<DraftResponse>>> write, CancellationToken ct)
    {
        Task<Result<DraftResponse>> ApplyAsync(AppDbContext context) => WriteLockedAsync(context, key, write, ct);
        return db.Database.CurrentTransaction is null ? ExecuteOwnedAsync(ApplyAsync, ct) : ApplyAsync(db);
    }

    private Task<Result<DraftResponse>> ExecuteOwnedAsync(Func<AppDbContext, Task<Result<DraftResponse>>> apply, CancellationToken ct)
    {
        var commitStarted = false;
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            // A retry after an unacknowledged commit must not perform the write again.
            if (commitStarted)
            {
                return Result<DraftResponse>.Unavailable(COMMIT_UNKNOWN);
            }
            // Use the request's configured options and tenant but never reuse a failed attempt's tracked entities.
            await using var attempt = (AppDbContext)ActivatorUtilities.CreateInstance(services, db.GetType());
            await using var transaction = await attempt.Database.BeginTransactionAsync(token);
            var result = await apply(attempt);
            if (result.IsSuccess)
            {
                commitStarted = true;
                return await ConfirmCommitAsync(transaction, result, token);
            }
            return result;
        }, ct);
    }

    private static async Task<Result<DraftResponse>> ConfirmCommitAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        Result<DraftResponse> result, CancellationToken ct)
    {
        try
        {
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (Exception error) when (error is DbException or IOException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            return Result.Unavailable(COMMIT_UNKNOWN);
        }
    }

    private async Task<Result<DraftResponse>> WriteLockedAsync(AppDbContext context, (long Tenant, long Form) key,
        Func<IFormDraftRepository, Task<Result<DraftResponse>>> write, CancellationToken ct)
    {
        try
        {
            await LockLiveTargetAsync(context, key, ct);
        }
        catch (Exception error) when (error.GetBaseException() is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.LockNotAvailable }
            or Microsoft.Data.SqlClient.SqlException { Number: 1222 })
        {
            ct.ThrowIfCancellationRequested();
            return Result.Unavailable("The live definition is being edited. Retry shortly.");
        }
        return await write(new FormDraftRepository(context, unique));
    }

    // A pointer change writes Forms; a legacy by-ID edit may write only FormDefinitions.
    private static async Task LockLiveTargetAsync(AppDbContext db, (long Tenant, long Form) key, CancellationToken ct)
    {
        if (db.Database.IsSqlServer())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT Id FROM Forms WITH (UPDLOCK, NOWAIT, INDEX(PK_Forms)) WHERE Id={key.Form} AND TenantId={key.Tenant};
                """, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT d.Id FROM FormDefinitions d WITH (UPDLOCK, NOWAIT, FORCESEEK, INDEX(PK_FormDefinitions))
                JOIN Forms f ON f.ActiveDefinitionId=d.Id WHERE f.Id={key.Form} AND d.FormId=f.Id AND d.TenantId={key.Tenant};
                """, ct);
            return;
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "Forms" WHERE "Id"={key.Form} AND "TenantId"={key.Tenant} FOR NO KEY UPDATE NOWAIT;
            SELECT d."Id" FROM "FormDefinitions" d JOIN "Forms" f ON f."ActiveDefinitionId"=d."Id"
            WHERE f."Id"={key.Form} AND d."FormId"=f."Id" AND d."TenantId"={key.Tenant} FOR NO KEY UPDATE OF d NOWAIT;
            """, ct);
    }
}
