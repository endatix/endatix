extern alias EndatixWebHost;

using System.Data.Common;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A second web host on the collection's database whose app store refuses to save an outbox row of one event type,
/// so a test can see what a failed event write leaves behind. With <c>transient: true</c> only the first save is
/// refused, as a transient fault, and the identity store retries up to twice, as a host with a retrying strategy does.
/// With <c>transient: true</c>, <see cref="LoseNextCommitReply"/> makes the next identity commit land in the database
/// but fail in the caller, as a connection lost before the reply does, so the strategy runs the work again;
/// <see cref="FailNextCommit"/> makes it fail before it lands; and <see cref="ChangeStampAtNextCheck"/> changes a
/// user's stamp after the next failed attempt, before the strategy asks whether that attempt landed.
/// </summary>
internal sealed class OutboxRefusingWebHost : IIntegrationTestHostFixture, IAsyncDisposable
{
    private readonly WebApplicationFactory<EndatixWebHost::Program> _factory;
    private readonly CommitFaults _commitFaults = new();

    public OutboxRefusingWebHost(EndatixIntegrationWebHostFixture fixture, string refusedEventType, bool transient = false)
    {
        Database = fixture.Database;
        var refusal = new RefuseOutboxRow(refusedEventType, transient ? 1 : int.MaxValue);
        _factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider)
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(refusal));
                if (transient)
                {
                    services.ConfigureDbContext<AppIdentityDbContext>(options => options
                        .ReplaceService<IExecutionStrategyFactory, RetryTwiceFactory>()
                        .AddInterceptors(_commitFaults));
                }
            }));

        // Reading Services starts the host; a failed start would otherwise leave it running.
        try
        {
            Seed = new IntegrationSeedBuilder(_factory.Services);
        }
        catch
        {
            _factory.Dispose();
            throw;
        }
    }

    public DatabaseInfrastructureFixture Database { get; }

    public DatabaseCheckpoint Checkpoint => Database.Checkpoint;

    public IServiceProvider Services => _factory.Services;

    public IntegrationSeedBuilder Seed { get; }

    public HttpClient CreateClient() => _factory.CreateClient();

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    /// <summary>The next identity commit lands, then throws a transient fault, as if its reply was lost.</summary>
    public void LoseNextCommitReply() => _commitFaults.LoseNextReply();

    /// <summary>The next identity commit throws a transient fault before it lands.</summary>
    public void FailNextCommit() => _commitFaults.FailNext();

    /// <summary>
    /// After the next failed attempt, before the strategy asks whether it landed, another writer changes the user's
    /// security stamp.
    /// </summary>
    public void ChangeStampAtNextCheck(long userId) => _commitFaults.ChangeStampAtNextCheck(userId);

    /// <summary>Counts the identity commits whose reply was lost.</summary>
    public int LostCommitReplies => _commitFaults.LostReplies;

    private sealed class CommitFaults : DbTransactionInterceptor
    {
        private int _loseReply;
        private int _fail;
        private int _lostReplies;
        private long _stampUserId;

        public int LostReplies => _lostReplies;

        public void LoseNextReply() => Interlocked.Exchange(ref _loseReply, 1);

        public void FailNext() => Interlocked.Exchange(ref _fail, 1);

        public void ChangeStampAtNextCheck(long userId) => Interlocked.Exchange(ref _stampUserId, userId);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            Interlocked.Exchange(ref _fail, 0) == 1
                ? throw new TransientRefusalException("The commit failed before it landed.")
                : base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _loseReply, 0) == 1)
            {
                Interlocked.Increment(ref _lostReplies);
                throw new TransientRefusalException("The commit landed, but its reply was lost.");
            }

            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }

        public void ChangeArmedStamp(DbContext identity)
        {
            var userId = Interlocked.Exchange(ref _stampUserId, 0);
            if (userId > 0)
            {
                identity.Set<AppUser>()
                    .Where(user => user.Id == userId)
                    .ExecuteUpdate(user => user.SetProperty(row => row.SecurityStamp, Guid.NewGuid().ToString()));
            }
        }
    }

    /// <summary>Throws on the first <paramref name="times"/> saves that would add an outbox row of <paramref name="eventType"/>.</summary>
    private sealed class RefuseOutboxRow(string eventType, int times) : SaveChangesInterceptor
    {
        private int _refused;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var addsRow = eventData.Context!.ChangeTracker.Entries<OutboxMessage>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.EventType == eventType);
            return addsRow && Interlocked.Increment(ref _refused) <= times
                ? throw new TransientRefusalException($"The {eventType} outbox row was refused.")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class TransientRefusalException(string message) : Exception(message);

    /// <summary>A strategy that retries up to twice on <see cref="TransientRefusalException"/>, with no delay.</summary>
    private sealed class RetryTwiceFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryTwice(dependencies);
    }

    private sealed class RetryTwice(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 2, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientRefusalException;

        // The strategy asks this right after a failed attempt and before it checks whether the attempt landed.
        protected override bool ShouldVerifySuccessOn(Exception exception)
        {
            var identity = Dependencies.CurrentContext.Context;
            identity.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors?
                .OfType<CommitFaults>().SingleOrDefault()?.ChangeArmedStamp(identity);
            return base.ShouldVerifySuccessOn(exception);
        }
    }
}
