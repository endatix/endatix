extern alias EndatixWebHost;

using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests;

/// <summary>
/// A second web host on the collection's database with the Reporting module on, which the shared host leaves off.
/// A test class that calls Reporting endpoints opts into it per test.
/// </summary>
/// <remarks>
/// Tests leave its <see cref="BackgroundWork"/> off. A relay with no handler for an event marks it delivered, so with
/// the shared host's relay on, a Reporting handler here would run for some events and not others. Tests trigger
/// Reporting work directly instead (compile, backfill).
/// </remarks>
internal sealed class ReportingWebHost : IIntegrationTestHostFixture, IAsyncDisposable
{
    private readonly WebApplicationFactory<EndatixWebHost::Program> _factory;

    /// <param name="fixture">The collection's host, whose database this host shares.</param>
    /// <param name="configure">Test services to register on top of the host's own.</param>
    /// <param name="inlineRebuilds">
    /// Runs reporting rebuilds in the request, as a host without the job queue does; the job queue itself stays on.
    /// </param>
    public ReportingWebHost(EndatixIntegrationWebHostFixture fixture, Action<IServiceCollection>? configure = null, bool inlineRebuilds = false)
    {
        Database = fixture.Database;
        _factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider)
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
                if (inlineRebuilds)
                {
                    builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Scoped<IRebuildRunner>(
                        provider => new InlineRebuildRunner(provider.GetRequiredService<RebuildRun>()))));
                }

                if (configure is not null)
                {
                    builder.ConfigureTestServices(configure);
                }
            });

        // Reading Services starts the host. A start that fails leaves the factory with no host to dispose: the
        // application's own app.Run() disposes the host it failed to start.
        Seed = new IntegrationSeedBuilder(_factory.Services);
    }

    public DatabaseInfrastructureFixture Database { get; }

    public DatabaseCheckpoint Checkpoint => Database.Checkpoint;

    public IServiceProvider Services => _factory.Services;

    public IntegrationSeedBuilder Seed { get; }

    public HttpClient CreateClient() => _factory.CreateClient();

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
