using System.Globalization;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Features.Email;
using Endatix.Core.Infrastructure.Result;
using Endatix.Framework.FeatureFlags;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Integrations.Slack;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// A <see cref="FanOutHost"/> with every module on, stub providers in place of mail, Slack and webhook endpoints, and
/// every job handler run under a <see cref="JobRunProbe"/>.
/// </summary>
internal sealed class ContractHost : IAsyncDisposable
{
    private readonly DatabaseCommandBoundaries _boundaries;

    private ContractHost(FanOutHost host, ProbeParts parts, DatabaseCommandBoundaries boundaries)
    {
        Host = host;
        Probe = parts.Probe;
        Providers = parts.Providers;
        _boundaries = boundaries;
    }

    public FanOutHost Host { get; }

    public JobRunProbe Probe { get; }

    public StubProviders Providers { get; }

    public IServiceProvider Services => Host.Services;

    /// <param name="fixture">The fixture whose server the host's database is created on.</param>
    /// <param name="addServices">Registers further services, such as test-only outbox work, before the probe wraps the handlers.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    public static async Task<ContractHost> StartAsync(
        DbIntegrationFixture fixture,
        Action<IServiceCollection>? addServices,
        CancellationToken cancellationToken)
    {
        var probe = new JobRunProbe();
        var parts = new ProbeParts(probe, new StubProviders(probe));
        var boundaries = new DatabaseCommandBoundaries(probe);
        try
        {
            var host = await FanOutHost.StartAsync(
                fixture,
                new FanOutHostSetup(services => Configure(services, parts, addServices))
                {
                    Settings = FeatureFlagCatalogue.Definitions.ToDictionary(
                        definition => $"Endatix:FeatureFlags:{definition.ConfigKey}", _ => (string?)"true"),
                },
                cancellationToken);
            return new ContractHost(host, parts, boundaries);
        }
        catch
        {
            boundaries.Dispose();
            throw;
        }
    }

    /// <summary>Delivers the pending messages and runs their jobs; throws when a job did not complete.</summary>
    public Task DeliverAsync(CancellationToken cancellationToken) => Host.DeliverOutboxAsync(cancellationToken);

    /// <summary>Tells the running handlers that the host is stopping, as a node does once it stops waiting for them.</summary>
    public void StopJobs() => Services.GetRequiredService<JobsShutdownSignal>().Raise();

    /// <summary>The database and the provider calls as they are now.</summary>
    public async Task<SideEffects> SideEffectsAsync(IReadOnlySet<string> ignoredTables, CancellationToken cancellationToken) =>
        new(await DatabaseFingerprint.TakeAsync(Host.Database, ignoredTables, cancellationToken), [.. Providers.Calls]);

    /// <summary>Runs <paramref name="run"/>'s job again, in a scope of its own, as the next attempt would.</summary>
    public async Task<Result> RunAgainAsync(JobRun run, CancellationToken cancellationToken)
    {
        await using var scope = Services.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>(run.Context.JobType);
        return await handler.ExecuteAsync(run.Context with { AttemptCount = run.Context.AttemptCount + 1 }, cancellationToken);
    }

    public async Task<List<JobRow>> JobsAsync(string jobType, CancellationToken cancellationToken) =>
    [
        .. (await Host.Database.QueryAsync(
                """SELECT "JobType", "Id", "Status", "AttemptCount", "ErrorMessage" FROM jobs."BackgroundJobs" ORDER BY "Id" """,
                reader => (JobType: reader.GetString(0), Row: new JobRow(
                    reader.GetInt64(1), (JobStatus)reader.GetInt32(2), reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetString(4))),
                cancellationToken))
            .Where(job => job.JobType == jobType)
            .Select(job => job.Row),
    ];

    public async Task<long> JobCountAsync(CancellationToken cancellationToken) =>
        (await Host.Database.QueryAsync(
            """SELECT COUNT(*) FROM jobs."BackgroundJobs" """,
            reader => Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            cancellationToken)).Single();

    public Task<List<long>> PendingMessagesAsync(CancellationToken cancellationToken) =>
        Host.Database.QueryAsync("""SELECT "Id" FROM "OutboxMessages" WHERE "Status" = 0""", reader => reader.GetInt64(0), cancellationToken);

    /// <summary>Makes sent messages pending again, as when the relay's mark of them as sent was lost.</summary>
    public Task MakePendingAgainAsync(IReadOnlyCollection<long> messageIds, CancellationToken cancellationToken) =>
        messageIds.Count == 0 ? Task.CompletedTask : Host.Database.ExecuteAsync(
            $"""
             UPDATE "OutboxMessages" SET "Status" = 0, "ProcessedAt" = NULL, "LockedBy" = NULL, "LockedUntil" = NULL, "NextAttemptAt" = NULL
             WHERE "Id" IN ({string.Join(',', messageIds)})
             """,
            cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _boundaries.Dispose();
        await Host.DisposeAsync();
    }

    private static void Configure(IServiceCollection services, ProbeParts parts, Action<IServiceCollection>? addServices)
    {
        services.AddSingleton(parts.Probe);
        services.AddSingleton(parts.Providers);
        services.Replace(ServiceDescriptor.Singleton(parts.Providers.Mail));
        services.AddHttpClient(SlackClient.HttpClientName).AddHttpMessageHandler(parts.Providers.NewHttpHandler);
        services.AddHttpClient(WebHookDeliveryJobHandler.HttpClientName).AddHttpMessageHandler(parts.Providers.NewHttpHandler);
        addServices?.Invoke(services);
        ProbedJobHandler.Wrap(services);
    }

    private sealed record ProbeParts(JobRunProbe Probe, StubProviders Providers);
}

/// <summary>A job's row as the runner left it.</summary>
internal sealed record JobRow(long Id, JobStatus Status, int AttemptCount, string? ErrorMessage);

/// <summary>What a test can see of the handlers' work: the database and the provider calls.</summary>
internal sealed record SideEffects(DatabaseFingerprint Database, IReadOnlyList<string> Calls)
{
    /// <summary>The changed tables and the new provider calls between this and <paramref name="later"/>.</summary>
    public IReadOnlyList<string> ChangesIn(SideEffects later) =>
        [.. Database.ChangedIn(later.Database), .. later.Calls.Skip(Calls.Count)];

    /// <summary>Every row and provider call between this and <paramref name="later"/>, one entry each.</summary>
    public IEnumerable<string> DeltaTo(SideEffects later) =>
        Database.DeltaTo(later.Database).Concat(later.Calls.Skip(Calls.Count).Select(call => $"call {call}"));
}
