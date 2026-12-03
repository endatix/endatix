extern alias EndatixWebHost;

using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A second web host on the collection's database whose app store refuses to save an outbox row of one event type,
/// so a test can see what a failed event write leaves behind.
/// </summary>
internal sealed class OutboxRefusingWebHost : IIntegrationTestHostFixture, IAsyncDisposable
{
    private readonly WebApplicationFactory<EndatixWebHost::Program> _factory;

    public OutboxRefusingWebHost(EndatixIntegrationWebHostFixture fixture, string refusedEventType)
    {
        Database = fixture.Database;
        _factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider)
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.ConfigureDbContext<AppDbContext>(options =>
                    options.AddInterceptors(new RefuseOutboxRow(refusedEventType)))));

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

    /// <summary>Throws on a save that would add an outbox row of <paramref name="eventType"/>.</summary>
    private sealed class RefuseOutboxRow(string eventType) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<OutboxMessage>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.EventType == eventType)
                ? throw new InvalidOperationException($"The {eventType} outbox row was refused.")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
