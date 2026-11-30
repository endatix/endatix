using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// Containerized database + <see cref="EndatixWebApplicationFactory" /> for one xUnit collection.
/// Database provider comes from <c>ENDATIX_TEST_DB_PROVIDER</c> (default PostgreSQL).
/// </summary>
public sealed class EndatixIntegrationWebHostFixture : IAsyncLifetime, IIntegrationTestHostFixture
{
    private IEndatixWebApplicationFactory? _factory;
    private readonly Lazy<PublishedFormAuthor> _authoring;

    public EndatixIntegrationWebHostFixture() => _authoring = new(() => new PublishedFormAuthor(Database));

    internal PublishedFormAuthor Authoring => _authoring.Value;

    public DatabaseInfrastructureFixture Database { get; } = new();

    public IEndatixWebApplicationFactory Factory =>
        _factory ?? throw new InvalidOperationException("The fixture is not initialized, so it has no host.");

    public DatabaseCheckpoint Checkpoint => Database.Checkpoint;

    /// <summary>
    /// Active test database provider (<c>ENDATIX_TEST_DB_PROVIDER</c>).
    /// </summary>
    public TestDatabaseProvider Provider => Database.Provider;

    IServiceProvider IIntegrationTestHostFixture.Services => Factory.Services;

    public IntegrationSeedBuilder Seed { get; private set; } = null!;

    /// <summary>The shared host's outbox relay and jobs scheduler, off until a test starts them.</summary>
    internal BackgroundWork BackgroundWork => BackgroundWork.Of(Factory.Services);

    public HttpClient CreateClient() => Factory.CreateClient();

    public async ValueTask InitializeAsync()
    {
        await Database.InitializeAsync();
        _factory = new EndatixWebApplicationFactory(Database.ConnectionString, Database.Provider);
        Seed = new IntegrationSeedBuilder(Factory.Services);

        await IntegrationHostWarmup.EnsureReadyAsync(Factory.Services, Factory.CreateClient);
    }

    // xUnit disposes a collection fixture whose InitializeAsync failed too, so the factory may never have been created;
    // its database session is released either way.
    public ValueTask DisposeAsync() => _authoring.IsValueCreated
        ? DisposalFailures.DisposeInOrderAsync(_authoring.Value.DisposeAsync, DisposeFixtureAsync, "the collection fixture")
        : DisposeFixtureAsync();

    private ValueTask DisposeFixtureAsync() =>
        _factory is null ? Database.DisposeAsync() : DisposalFailures.DisposeHostThenDatabaseAsync(_factory, Database);
}
