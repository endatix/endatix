using Endatix.Core.Infrastructure.Result;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity;

/// <summary>Runs work that saves through several identity statements as one unit.</summary>
internal static class IdentityTransactions
{
    /// <summary>
    /// Runs <paramref name="work"/> in one transaction on <paramref name="identityDbContext"/>, under the store's
    /// execution strategy, and commits only when it succeeds. <c>UserManager</c> saves through the same scoped context,
    /// so its saves join the transaction. Work that fails or throws rolls back, and the change tracker is cleared so no
    /// later save writes its changes.
    /// </summary>
    public static Task<Result<T>> InTransactionAsync<T>(
        this AppIdentityDbContext identityDbContext,
        Func<Task<Result<T>>> work,
        CancellationToken cancellationToken)
    {
        var database = identityDbContext.Database;
        return database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await database.BeginTransactionAsync(token);
            var result = await RunClearingOnFailureAsync(identityDbContext, work);
            if (result.IsSuccess)
            {
                await transaction.CommitAsync(token);
            }

            return result;
        }, cancellationToken);
    }

    private static async Task<Result<T>> RunClearingOnFailureAsync<T>(AppIdentityDbContext identityDbContext, Func<Task<Result<T>>> work)
    {
        try
        {
            var result = await work();
            if (!result.IsSuccess)
            {
                identityDbContext.ChangeTracker.Clear();
            }

            return result;
        }
        catch
        {
            identityDbContext.ChangeTracker.Clear();
            throw;
        }
    }
}
