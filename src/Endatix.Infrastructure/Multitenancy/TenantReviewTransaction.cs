using System.Data;
using System.Data.Common;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Endatix.Infrastructure.Multitenancy;

internal sealed class TenantReviewTransaction(AppDbContext db, IUniqueConstraintViolationChecker unique)
{
    internal async Task<Result<T>> RunAsync<T>(Func<Task<Result<T>>> work, CancellationToken ct)
    {
        if (!Supported)
        {
            return Result.Unavailable("Draft reviews require a supported transaction store.");
        }
        try
        {
            return await RetryAsync(work, ct);
        }
        catch (Exception error) when (error is DbException or DbUpdateException or Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException)
        {
            return Result.Unavailable("The draft review transaction store is unavailable.");
        }
    }

    private async Task<Result<T>> RetryAsync<T>(Func<Task<Result<T>>> work, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await db.Database.CreateExecutionStrategy().ExecuteAsync(() => AttemptAsync(work, ct));
            }
            catch (Exception error) when (Contended(error))
            {
                // The winning attempt may already have committed its proposal or receipt.
            }
        }
        return Result.Unavailable("The draft review is busy. Retry the same request.");
    }

    private bool Supported => db.Database.IsSqlServer() || db.Database.IsNpgsql();

    private async Task<Result<T>> AttemptAsync<T>(Func<Task<Result<T>>> work, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var result = await work();
        if (result.IsSuccess)
        {
            await tx.CommitAsync(ct);
        }
        return result;
    }

    private bool Contended(Exception error) => error.GetBaseException() switch
    {
        PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected } => true,
        SqlException { Number: 1205 } => true,
        _ => error is DbUpdateConcurrencyException || error is DbUpdateException update && unique.AnalyzeUniqueConstraint(update).IsUniqueConstraintViolation
    };
}
