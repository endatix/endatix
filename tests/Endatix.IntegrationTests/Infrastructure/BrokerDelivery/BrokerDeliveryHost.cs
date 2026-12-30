using System.Globalization;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.Infrastructure.BrokerDelivery;

/// <summary>A web host on a database of its own that delivers its outbox through <see cref="ITestBroker"/>.</summary>
internal static class BrokerDeliveryHost
{
    public const string EVENT_TYPE = "probe.happened";
    public const string FIRST_QUEUE = "BrokerProbeFirst";
    public const string SECOND_QUEUE = "BrokerProbeSecond";
    public const string BODY = """{"formId":"12","submissionId":"34"}""";

    public const int PENDING = 0;
    public const int SENT = 1;
    public const int FAILED = 2;

    /// <summary>Starts the host with its relay off; the test starts it once its rows are in.</summary>
    public static Task<FanOutHost> StartBrokerHostAsync(
        this DbIntegrationFixture fixture,
        BrokerHostSetup setup,
        CancellationToken cancellationToken) =>
        FanOutHost.StartAsync(
            fixture,
            new FanOutHostSetup(services =>
            {
                services.AddOutboxJobSubscription(EVENT_TYPE, message => new FirstProbe(message.Id));
                services.AddOutboxJobSubscription(EVENT_TYPE, message => new SecondProbe(message.Id));
            })
            {
                ConfigureAppServices = services =>
                {
                    setup.Broker.Register(services);
                    services.UseBrokerOutboxDelivery();
                },
                Settings = setup.Broker.Settings.Concat(setup.Settings).ToDictionary(),
            },
            cancellationToken);

    public static void StartRelay(this FanOutHost host) => BackgroundWork.Of(host.Services).StartRelay();

    /// <summary>Inserts pending rows of <see cref="EVENT_TYPE"/> in one statement, so one claim can take them all.</summary>
    public static Task InsertRowsAsync(this FanOutHost host, IEnumerable<long> ids, string? body, CancellationToken cancellationToken)
    {
        var bodyValue = body is null ? "NULL" : $"'{body}'";
        var values = ids.Select(id =>
            $"({id.ToString(CultureInfo.InvariantCulture)}, '{EVENT_TYPE}', '{{}}', {bodyValue}, 5, @now, 1, 0, 0, @now, 'false')");
        return host.Database.ExecuteAsync(
            $"""
             INSERT INTO "OutboxMessages" ("Id", "EventType", "Payload", "MessageBody", "TenantId", "OccurredAt", "SchemaVersion", "Status", "Attempts", "CreatedAt", "IsDeleted")
             VALUES {string.Join(", ", values)}
             """,
            new Dictionary<string, object> { ["@now"] = DateTime.UtcNow },
            cancellationToken);
    }

    /// <summary>The rows' status, attempts and whether a relay still holds them, by id.</summary>
    public static async Task<List<(long Id, int Status, int Attempts, bool Locked)>> ReadRowsAsync(
        this FanOutHost host,
        CancellationToken cancellationToken) =>
        await host.Database.QueryAsync(
            """SELECT "Id", "Status", "Attempts", "LockedBy" FROM "OutboxMessages" ORDER BY "Id" """,
            reader => (reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), !reader.IsDBNull(3)),
            cancellationToken);

    internal sealed record FirstProbe(long OutboxMessageId) : IBackgroundJobPayload
    {
        public static string JobType => FIRST_QUEUE;
    }

    internal sealed record SecondProbe(long OutboxMessageId) : IBackgroundJobPayload
    {
        public static string JobType => SECOND_QUEUE;
    }
}

/// <summary>The broker a <see cref="BrokerDeliveryHost"/> delivers through, and the outbox settings the test sets.</summary>
internal sealed record BrokerHostSetup(ITestBroker Broker, IReadOnlyDictionary<string, string?> Settings);
