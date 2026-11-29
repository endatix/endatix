using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationLock(AppDbContext db, IServiceScopeFactory scopes, ILogger<PublicationLock> logger)
{
    internal Task<(T Value, bool Unconfirmed)> ExecuteAsync<TService, T>((long TenantId, long FormId) form,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull =>
        ExecuteAsync((form.TenantId, form.FormId.ToString(CultureInfo.InvariantCulture)), write, ct);

    internal Task<(T Value, bool Unconfirmed)> ExecuteFollowUpAsync<TService, T>(PublicationKey key,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull =>
        ExecuteAsync((key.TenantId, $"follow-up:{key.Id.ToString(CultureInfo.InvariantCulture)}"), write, ct);

    private async Task<(T Value, bool Unconfirmed)> ExecuteAsync<TService, T>((long TenantId, string Resource) section,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull
    {
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(
            token => AttemptAsync(section, write, token), ct);
        if (result.Busy is { } busy)
        {
            // The provider classifies TimeoutException as retryable. The named lock has its own wait budget.
            ExceptionDispatchInfo.Throw(busy);
        }
        return (result.Value, result.Unconfirmed);
    }

    private readonly record struct AttemptResult<T>(T Value, bool Unconfirmed, TransactionLockTimeoutException? Busy = null);

    private sealed class CommitBoundary<T>
    {
        internal AttemptResult<T>? Unconfirmed { get; set; }
    }

    private async Task<AttemptResult<T>> AttemptAsync<TService, T>((long TenantId, string Resource) section,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull
    {
        var boundary = new CommitBoundary<T>();
        try
        {
            var result = await WriteAsync(section, (write, boundary), ct);
            return new(result, false);
        }
        catch (Exception error) when (boundary.Unconfirmed is { } unconfirmed)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Could not confirm the publication transaction for {Resource}", section.Resource);
            return unconfirmed;
        }
        catch (TransactionLockTimeoutException busy)
        {
            return new(default!, false, busy);
        }
    }

    private async Task<T> WriteAsync<TService, T>((long TenantId, string Resource) section,
        (Func<TService, CancellationToken, Task<(T Value, bool Commit)>> Apply, CommitBoundary<T> Boundary) write, CancellationToken ct)
        where TService : notnull
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = ForTenant(scope, section.TenantId);
        await using var transaction = await BeginAsync(services, section.Resource, ct);
        var result = await write.Apply(services.GetRequiredService<TService>(), ct);
        if (result.Commit)
        {
            ct.ThrowIfCancellationRequested();
            // Disposal can fail after COMMIT as well. Remember the exact prepared result across both.
            write.Boundary.Unconfirmed = new(result.Value, true);
            await transaction.CommitAsync(ct);
        }
        return result.Value;
    }

    internal async Task<string?> ObserveStatusAsync(PublicationKey key, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var observer = ForTenant(scope, key.TenantId).GetRequiredService<AppDbContext>();
            return await Rows(observer, key).Select(p => p.Status).SingleOrDefaultAsync(deadline.Token);
        }
        catch (Exception error) when (error is DbException or TimeoutException or RetryLimitExceededException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Could not verify publication {PublicationId}", key.Id);
            return null;
        }
    }

    internal static IQueryable<FormPublication> Rows(AppDbContext context, PublicationKey key) =>
        context.FormPublications.Where(p => p.Id == key.Id && p.FormId == key.FormId && p.TenantId == key.TenantId);

    private static Task<IDbContextTransaction> BeginAsync(IServiceProvider services, string resource, CancellationToken ct) =>
        services.GetRequiredService<ITransactionLock>().BeginLockedTransactionAsync(services.GetRequiredService<AppDbContext>().Database,
            new TransactionLockRequest(TransactionLockScopes.FORM_PUBLICATION, resource)
        { Timeout = TimeSpan.FromSeconds(5) }, ct);

    private static IServiceProvider ForTenant(AsyncServiceScope scope, long tenantId)
    {
        var services = scope.ServiceProvider;
        var tenant = services.GetRequiredService<ITenantContext>();
        if (tenant is TenantContext writable)
        {
            writable.SetTenant(tenantId);
        }
        if (tenant.TenantId != tenantId)
        {
            throw new InvalidOperationException("The publication scope does not match the operation tenant.");
        }
        return services;
    }
}
