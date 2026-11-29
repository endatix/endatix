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

internal sealed class FormDraftSession(AppDbContext db, IFormDraftRepository repository, IServiceScopeFactory scopes) : IFormDraftSession
{
    private const string COMMIT_UNKNOWN = "The draft write could not be confirmed. Reload the draft before retrying.";

    public IFormDraftRepository Repository => repository;

    public Task<Result<DraftResponse>> WriteLockedAsync((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<DraftResponse>>> write, CancellationToken ct)
    {
        Task<Result<DraftResponse>> ApplyAsync(IFormDraftRepository drafts) =>
            drafts.WriteAgainstLiveAsync(key, () => write(drafts), ct);

        if (db.Database.CurrentTransaction is { } transaction)
        {
            return db.Database.IsNpgsql() ? JoinPostgresAsync(transaction, () => ApplyAsync(repository), ct) : ApplyAsync(repository);
        }
        // A prior command in this request may have tracked the old head. An owned write uses another scope.
        var tracked = db.ChangeTracker.Entries<FormDraft>().SingleOrDefault(e => e.Entity.FormId == key.Form && e.Entity.TenantId == key.Tenant);
        if (tracked?.State == EntityState.Unchanged)
        {
            tracked.State = EntityState.Detached;
        }
        return db.Database.CreateExecutionStrategy().ExecuteAsync(token => OwnedAttemptAsync(ApplyAsync, token), ct);
    }

    private async Task<Result<DraftResponse>> OwnedAttemptAsync(Func<IFormDraftRepository, Task<Result<DraftResponse>>> apply, CancellationToken ct)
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
            return Result.Unavailable(COMMIT_UNKNOWN);
        }
        catch (DeadlockVictimException)
        {
            return Result.Unavailable("The draft write was rolled back due to contention. Reload before retrying.");
        }
    }

    private async Task<Result<DraftResponse>> RunInScopeAsync(Func<IFormDraftRepository, Task<Result<DraftResponse>>> apply, Action startingCommit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var context = ResolveAttemptContext(services);
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        var result = await apply(services.GetRequiredService<IFormDraftRepository>());
        if (result.IsSuccess)
        {
            startingCommit();
            await transaction.CommitAsync(ct);
        }
        return result;
    }

    private static async Task<Result<DraftResponse>> JoinPostgresAsync(IDbContextTransaction transaction, Func<Task<Result<DraftResponse>>> apply, CancellationToken ct)
    {
        // A NOWAIT/lock-timeout error aborts the PostgreSQL transaction until rolled back to a savepoint.
        var savepoint = "discard_" + Guid.NewGuid().ToString("N");
        await transaction.CreateSavepointAsync(savepoint, ct);
        var result = await apply();
        if (!result.IsSuccess)
        {
            await transaction.RollbackToSavepointAsync(savepoint, ct);
        }
        await transaction.ReleaseSavepointAsync(savepoint, ct);
        return result;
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
