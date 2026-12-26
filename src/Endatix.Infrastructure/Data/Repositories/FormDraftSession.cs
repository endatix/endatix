using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed class FormDraftSession(AppDbContext db, FormDraftRepository repository, IServiceScopeFactory scopes) : IFormDraftSession
{
    public IFormDraftRepository Repository => repository;

    public Task<Result<T>> WriteLockedAsync<T>((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<T>>> write, CancellationToken ct) =>
        InTransactionAsync(key, drafts => drafts.WriteProjectedAsync(key, () => write(drafts), ct), ct);

    public Task<Result<T>> DiscardLockedAsync<T>((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<T>>> discard, CancellationToken ct) =>
        InTransactionAsync(key, drafts => drafts.WriteUnlessPublishingAsync(key, () => discard(drafts), ct), ct);

    private Task<Result<T>> InTransactionAsync<T>((long Tenant, long Form) key, Func<FormDraftRepository, Task<Result<T>>> apply, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is { } transaction)
        {
            return db.Database.IsNpgsql() ? JoinPostgresAsync(transaction, () => apply(repository), ct) : apply(repository);
        }
        // A prior command in this request may have tracked the old head. An owned write uses another scope.
        var tracked = db.ChangeTracker.Entries<FormDraft>().SingleOrDefault(e => e.Entity.FormId == key.Form && e.Entity.TenantId == key.Tenant);
        if (tracked?.State == EntityState.Unchanged)
        {
            tracked.State = EntityState.Detached;
        }
        return db.Database.CreateExecutionStrategy().ExecuteAsync(token => OwnedAttemptAsync(apply, token), ct);
    }

    private async Task<Result<T>> OwnedAttemptAsync<T>(Func<FormDraftRepository, Task<Result<T>>> apply, CancellationToken ct)
    {
        var commitStarted = false;
        try
        {
            return await RunInScopeAsync(apply, () => commitStarted = true, ct);
        }
        catch (Exception) when (commitStarted)
        {
            // Commit or cleanup can lose its acknowledgement. Do not replay an unverified mutation.
            ct.ThrowIfCancellationRequested();
            return Result.Unavailable(DraftErrors.WRITE_UNCONFIRMED);
        }
        catch (Exception error) when (error is DeadlockVictimException || DatabaseDeadlocks.IsVictim(error))
        {
            return Result.Unavailable(DraftErrors.WRITE_ROLLED_BACK);
        }
    }

    private async Task<Result<T>> RunInScopeAsync<T>(Func<FormDraftRepository, Task<Result<T>>> apply, Action startingCommit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = ResolveAttemptContext(services);
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        var result = await apply(services.GetRequiredService<FormDraftRepository>());
        if (result.IsSuccess)
        {
            startingCommit();
            await transaction.CommitAsync(ct);
        }
        return result;
    }

    private static async Task<Result<T>> JoinPostgresAsync<T>(IDbContextTransaction transaction, Func<Task<Result<T>>> apply, CancellationToken ct)
    {
        // A NOWAIT/lock-timeout error aborts the PostgreSQL transaction until rolled back to a savepoint.
        var savepoint = "draft_" + Guid.NewGuid().ToString("N");
        await transaction.CreateSavepointAsync(savepoint, ct);
        var result = await ApplyOrRollBackAsync(transaction, savepoint, apply);
        if (!result.IsSuccess)
        {
            await transaction.RollbackToSavepointAsync(savepoint, ct);
        }
        await transaction.ReleaseSavepointAsync(savepoint, ct);
        return result;
    }

    private static async Task<Result<T>> ApplyOrRollBackAsync<T>(IDbContextTransaction transaction, string savepoint, Func<Task<Result<T>>> apply)
    {
        try
        {
            return await apply();
        }
        catch
        {
            await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
            throw;
        }
    }

    private AppDbContext ResolveAttemptContext(IServiceProvider services)
    {
        // A retry gets fresh scoped repositories and tracking, but keeps the authenticated request tenant.
        var tenant = services.GetRequiredService<ITenantContext>();
        if (tenant is TenantContext scoped)
        {
            scoped.SetTenant(db.GetTenantId());
        }
        if (tenant.TenantId != db.GetTenantId())
        {
            throw new InvalidOperationException("The draft write scope does not match the request tenant.");
        }
        return services.GetRequiredService<AppDbContext>();
    }
}
