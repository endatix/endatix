using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>Owns only the transaction and a non-owning writer created for this attempt.</summary>
internal sealed class TransitionSessionWriter(AppIdentityDbContext identity, AppDbContext app)
{
    internal const string UNAVAILABLE = "Tenant switching is unavailable on this deployment. Sign out and sign in again to return to your home tenant.";
    private IDbContextTransaction? _transaction;
    private LoginSessionBinding? _written;
    private bool _inAttempt;
    internal AppIdentityDbContext? Current { get; private set; }
    internal bool HasTransaction => _transaction is not null;

    internal void BeginAttempt() => _inAttempt = true;

    internal async Task<bool> OpenAsync(CancellationToken ct)
    {
        if (!_inAttempt || _transaction is not null)
        {
            throw new InvalidOperationException("Tenant transition requires a new audit transaction.");
        }

        // The handler has already read the actor and checked the requested tenant.
        _transaction = await app.Database.BeginTransactionAsync(ct);
        if (!await TransitionDatabase.CanEnlistAsync(app, identity, ct))
        {
            return false;
        }

        Current = CreateWriter();
        return TryEnlist(Current, _transaction);
    }

    private AppIdentityDbContext CreateWriter() => CreateWriter(identity, app);

    internal async Task<Result<T>> ReadInExistingTransactionAsync<T>(Func<AppIdentityDbContext, Task<Result<T>>> work, CancellationToken ct)
    {
        if (app.Database.CurrentTransaction is not { } tx || !await TransitionDatabase.CanEnlistAsync(app, identity, ct))
        {
            return Result.Unavailable("Review authorization requires a shared transaction store.");
        }
        await using var reader = CreateWriter();
        return TryEnlist(reader, tx) ? await work(reader) : Result.Unavailable("Review authorization cannot join the draft transaction.");
    }

    internal static AppIdentityDbContext CreateWriter(AppIdentityDbContext identity, AppDbContext app)
    {
        var options = (DbContextOptions<AppIdentityDbContext>)identity.GetService<IDbContextOptions>();
        var builder = new DbContextOptionsBuilder<AppIdentityDbContext>(options);
        var connection = app.Database.GetDbConnection();
        if (identity.Database.IsSqlServer())
        {
            builder.UseSqlServer(connection, false, sql => sql.ExecutionStrategy(NoIndependentRetry));
        }
        else
        {
            builder.UseNpgsql(connection, false, pg => pg.ExecutionStrategy(NoIndependentRetry));
        }

        return new AppIdentityDbContext(builder.Options);
    }

    private static IExecutionStrategy NoIndependentRetry(ExecutionStrategyDependencies dependencies) =>
        new NonRetryingExecutionStrategy(dependencies);

    internal static bool TryEnlist(AppIdentityDbContext writer, IDbContextTransaction transaction)
    {
        try
        {
            return writer.Database.UseTransaction(transaction.GetDbTransaction()) is not null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    internal void RecordWrite(LoginSessionBinding binding) => _written = binding;

    internal async Task CommitAsync(CancellationToken ct)
    {
        if (_transaction is null || _written is not { } binding)
        {
            throw new InvalidOperationException("No session transition to commit.");
        }

        try
        {
            await _transaction.CommitAsync(ct);
        }
        catch
        {
            if (!await WasCommittedAsync(binding))
            {
                throw;
            }
        }
    }

    private async Task<bool> WasCommittedAsync(LoginSessionBinding binding)
    {
        // Release the owner's connection before verification, even for a single-connection pool.
        await EndAttemptAsync();
        await using var verification = CreateWriter();
        return await verification.LoginSessions.AsNoTracking().AnyAsync(
            row => row.Id == binding.SessionId && row.ContextId == binding.ContextId, CancellationToken.None);
    }

    internal async Task EndAttemptAsync()
    {
        var current = Current;
        var transaction = _transaction;
        Current = null;
        _transaction = null;
        _written = null;
        _inAttempt = false;
        try
        {
            await (current?.DisposeAsync() ?? ValueTask.CompletedTask);
        }
        finally
        {
            await (transaction?.DisposeAsync() ?? ValueTask.CompletedTask);
        }
    }
}
