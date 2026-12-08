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
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A second web host on the collection's database whose app store refuses to save an outbox row of one event type,
/// so a test can see what a failed event write leaves behind. With <c>transient: true</c> only the first save is
/// refused, as a transient fault, and the identity store retries once, as a host with a retrying strategy does.
/// With <c>transient: true</c>, <see cref="LoseNextCommitReply"/> makes the next identity commit land in the database
/// but fail in the caller, as a connection lost before the reply does, so the strategy runs the work again.
/// </summary>
internal sealed class OutboxRefusingWebHost : IIntegrationTestHostFixture, IAsyncDisposable
{
    private readonly WebApplicationFactory<EndatixWebHost::Program> _factory;
    private readonly LoseCommitReply _lostReply = new();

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
                        .ReplaceService<IExecutionStrategyFactory, RetryOnceFactory>()
                        .AddInterceptors(_lostReply));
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
    public void LoseNextCommitReply() => _lostReply.Arm();

    /// <summary>Counts the identity commits whose reply was lost.</summary>
    public int LostCommitReplies => _lostReply.Lost;

    private sealed class LoseCommitReply : DbTransactionInterceptor
    {
        private int _armed;
        private int _lost;

        public int Lost => _lost;

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Interlocked.Increment(ref _lost);
                throw new TransientRefusalException("The commit landed, but its reply was lost.");
            }

            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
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

    /// <summary>A strategy that retries once on <see cref="TransientRefusalException"/>, with no delay.</summary>
    private sealed class RetryOnceFactory(ExecutionStrategyDependencies dependencies) : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryOnce(dependencies);
    }

    private sealed class RetryOnce(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientRefusalException;
    }
}
