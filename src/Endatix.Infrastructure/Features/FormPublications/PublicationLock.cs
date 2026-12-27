using System.Data.Common;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Multitenancy;
using Microsoft.Data.SqlClient;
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
        ExecuteAsync(new Section(form.TenantId, FormResource(form)), write, ct);

    /// <summary>The lock that admits and commits a form's publications, for another write of the form to take.</summary>
    internal static TransactionLockRequest RequestFor((long TenantId, long FormId) form) => RequestFor(FormResource(form));

    private static string FormResource((long TenantId, long FormId) form) =>
        string.Create(CultureInfo.InvariantCulture, $"{form.TenantId}:{form.FormId}");

    private static TransactionLockRequest RequestFor(string resource) =>
        new(TransactionLockScopes.FormPublication, resource) { Timeout = TimeSpan.FromSeconds(5) };

    // Use the same delivery key for both serial stages, including existing follow-up deliveries.
    internal Task<(T Value, bool Unconfirmed)> ExecuteStageAsync<TService, T>(PublicationKey key,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull =>
        ExecuteAsync(new Section(key.TenantId, string.Create(CultureInfo.InvariantCulture, $"{key.TenantId}:follow-up:{key.Id}"), EnableSavepoints), write, ct);

    private sealed record Section(long TenantId, string Resource, Action<AppDbContext>? Configure = null);

    private async Task<(T Value, bool Unconfirmed)> ExecuteAsync<TService, T>(Section section,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull
    {
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(
            token => AttemptAsync(section, write, token), ct);
        if (result.Error is { } error)
        {
            // A bounded lock wait or an attempt that ran effects must not be retried by EF.
            ExceptionDispatchInfo.Throw(error);
        }
        return (result.Value, result.Unconfirmed);
    }

    private readonly record struct AttemptResult<T>(T Value, bool Unconfirmed, Exception? Error = null);

    private sealed class CommitBoundary<T>
    {
        internal AttemptResult<T>? Unconfirmed { get; set; }
        internal PublicationAttempt? Attempt { get; set; }
    }

    private async Task<AttemptResult<T>> AttemptAsync<TService, T>(Section section,
        Func<TService, CancellationToken, Task<(T Value, bool Commit)>> write, CancellationToken ct)
        where TService : notnull
    {
        var boundary = new CommitBoundary<T>();
        try
        {
            return new(await WriteAsync(section, (write, boundary), ct), false);
        }
        catch (Exception error) when (boundary.Unconfirmed is { } unconfirmed)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Could not confirm the publication transaction for {Resource}", section.Resource);
            return unconfirmed;
        }
        catch (Exception error) when (error is TransactionLockTimeoutException || boundary.Attempt?.HasRunEffects == true)
        {
            return new(default!, false, error);
        }
    }

    private async Task<T> WriteAsync<TService, T>(Section section,
        (Func<TService, CancellationToken, Task<(T Value, bool Commit)>> Apply, CommitBoundary<T> Boundary) write, CancellationToken ct)
        where TService : notnull
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = ForTenant(scope, section.TenantId);
        write.Boundary.Attempt = services.GetRequiredService<PublicationAttempt>();
        section.Configure?.Invoke(services.GetRequiredService<AppDbContext>());
        await using var transaction = await BeginAsync(services, section.Resource, ct);
        var (value, commit) = await write.Apply(services.GetRequiredService<TService>(), ct);
        if (commit)
        {
            ct.ThrowIfCancellationRequested();
            // Disposal can fail after COMMIT as well. Remember the exact prepared result across both.
            write.Boundary.Unconfirmed = new(value, true);
            await transaction.CommitAsync(ct);
        }
        return value;
    }

    private static void EnableSavepoints(AppDbContext context)
    {
        // SQL Server disables savepoints on MARS connections. This dedicated scope runs one command at a time.
        if (context.Database.IsSqlServer() && context.Database.GetConnectionString() is { } connectionString &&
            new SqlConnectionStringBuilder(connectionString) is { MultipleActiveResultSets: true } settings)
        {
            settings.MultipleActiveResultSets = false;
            context.Database.SetConnectionString(settings.ConnectionString);
        }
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

    // Two statements, the form first: joined, the read held the publication while it waited for the form, and the live commit
    // holds the form while it writes the publication. On SQL Server without READ_COMMITTED_SNAPSHOT that is a deadlock.
    internal static async Task<FormPublication?> FindVisibleAsync(AppDbContext context, PublicationKey key, CancellationToken ct) =>
        await context.Forms.AnyAsync(f => f.Id == key.FormId && f.TenantId == key.TenantId, ct)
            ? await Rows(context, key).SingleOrDefaultAsync(ct)
            : null;

    private static Task<IDbContextTransaction> BeginAsync(IServiceProvider services, string resource, CancellationToken ct) =>
        services.GetRequiredService<ITransactionLock>().BeginLockedTransactionAsync(services.GetRequiredService<AppDbContext>().Database,
            RequestFor(resource), ct);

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
