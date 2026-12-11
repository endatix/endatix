using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// One transaction over the identity and app stores, so a change to a user and the outbox row it raises commit
/// together or not at all.
/// </summary>
internal sealed class IdentityAppTransaction(AppIdentityDbContext identityDbContext, AppDbContext appDbContext)
{
    /// <summary>
    /// Runs the work in an identity transaction that the app store joins, under the identity store's execution
    /// strategy, and commits only when the work's <see cref="IdentityAppWork{TResult}.Commits"/> accepts its result. An
    /// attempt that does not commit rolls both stores back and leaves neither change tracker holding its changes, so a
    /// retry starts clean. The work must read what it changes again on every attempt.
    /// </summary>
    /// <exception cref="InvalidOperationException">The two stores have different connection strings.</exception>
    public Task<TResult> RunAsync<TResult>(IdentityAppWork<TResult> work, CancellationToken cancellationToken)
    {
        var identity = identityDbContext.Database;
        EnsureOneDatabase(identity, appDbContext.Database);
        var commit = new CommitAttempt();
        Func<DbContext, int, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded = work.Landed is null
            ? null
            : (_, _, ct) => commit.Started ? work.Landed(ct) : Task.FromResult(new ExecutionResult<TResult>(false, default!));
        return identity.CreateExecutionStrategy().ExecuteAsync(
            0,
            (_, _, ct) => AttemptAsync(work, commit, ct),
            verifySucceeded,
            cancellationToken);
    }

    // The strategy asks whether an attempt landed after any transient failure, but only one that reached its commit
    // can have landed: asking after an earlier failure could take another writer's change for this one.
    private async Task<TResult> AttemptAsync<TResult>(
        IdentityAppWork<TResult> work,
        CommitAttempt commit,
        CancellationToken cancellationToken)
    {
        commit.Started = false;
        await using var section = await BeginJoinedAsync(cancellationToken);
        try
        {
            var result = await work.Run();
            await (work.Commits(result) ? commit.CommitAsync(section, cancellationToken) : ForgetIdentityChangesAsync());
            return result;
        }
        catch
        {
            await ForgetIdentityChangesAsync();
            throw;
        }
    }

    // The section rolls the rows back and clears the app store's tracker; the identity store's is cleared here.
    private Task ForgetIdentityChangesAsync()
    {
        identityDbContext.ChangeTracker.Clear();
        return Task.CompletedTask;
    }

    /// <summary>Begins the identity transaction and joins the app store to it, on the identity store's connection.</summary>
    private async Task<LockedSection> BeginJoinedAsync(CancellationToken cancellationToken)
    {
        var identity = identityDbContext.Database;
        var section = new LockedSection(await identity.BeginTransactionAsync(cancellationToken), appDbContext);
        try
        {
            appDbContext.Database.SetDbConnection(identity.GetDbConnection());
            await appDbContext.Database.UseTransactionAsync(identity.CurrentTransaction!.GetDbTransaction(), cancellationToken);
            return section;
        }
        catch
        {
            await section.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Refuses a host that gives the identity and app stores different connection strings, rather than writing the
    /// user to one database and its outbox row to another.
    /// </summary>
    /// <exception cref="InvalidOperationException">The two stores have different connection strings.</exception>
    internal static void EnsureOneDatabase(DatabaseFacade identity, DatabaseFacade app)
    {
        if (!InOneDatabase(identity, app))
        {
            throw new InvalidOperationException(
                $"Changing a user with its outbox row needs {nameof(AppIdentityDbContext)} and {nameof(AppDbContext)} in one database, but their connection strings differ.");
        }
    }

    /// <summary>Whether the two stores can share one transaction: the same connection, or the same connection string.</summary>
    internal static bool InOneDatabase(DatabaseFacade identity, DatabaseFacade app) =>
        // A context already joined in this request shares the connection itself.
        ReferenceEquals(identity.GetDbConnection(), app.GetDbConnection())
        || string.Equals(identity.GetConnectionString(), app.GetConnectionString(), StringComparison.Ordinal);

    /// <summary>Whether the current attempt has started its commit.</summary>
    private sealed class CommitAttempt
    {
        public bool Started { get; set; }

        public Task CommitAsync(LockedSection section, CancellationToken cancellationToken)
        {
            Started = true;
            return section.CommitAsync(cancellationToken);
        }
    }
}

/// <summary>The work an <see cref="IdentityAppTransaction"/> runs.</summary>
/// <param name="Run">Changes the user and writes its outbox row; it must read the user again on every attempt.</param>
/// <param name="Commits">Whether a result is one to commit.</param>
/// <param name="Landed">
/// After an attempt whose commit may have landed though its reply was lost, whether it did, and the result to answer
/// with. Without it, such an attempt is simply run again.
/// </param>
internal sealed record IdentityAppWork<TResult>(
    Func<Task<TResult>> Run,
    Func<TResult, bool> Commits,
    Func<CancellationToken, Task<ExecutionResult<TResult>>>? Landed = null);
