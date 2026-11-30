using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Outbox.Engine;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Endatix.IntegrationTests;

public sealed partial class OutboxFanOutTests
{
    [Fact]
    public async Task Relay_recovers_across_a_broker_restart_and_reconciles_each_subscriber()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(fixture, BrokerSetup(), ct);
        await host.InsertMessageAsync(new OutboxRow(77, "test.event", 5), ct);
        Assert.True(await host.WaitForMessageAsync(77, row => row.Status == 1, ct));

        Assert.Equal(0, (await broker.Broker.ExecAsync(["rabbitmqctl", "stop_app"], ct)).ExitCode);
        for (var id = 78; id < 83; id++)
        {
            await host.InsertMessageAsync(new OutboxRow(id, "test.event", 5), ct);
        }
        Assert.True(await host.WaitForMessageAsync(78, row => row.Status == 0 && row.Attempts > 0, ct));
        Assert.Equal(0, (await broker.Broker.ExecAsync(["rabbitmqctl", "start_app"], ct)).ExitCode);

        Assert.True(await JobsTestWait.UntilAsync(async () => await host.Database.CountAsync(
            """SELECT COUNT(*) FROM jobs."BackgroundJobs" WHERE "JobType" IN ('S1','S2')""", ct) == 12, TimeSpan.FromMinutes(2), ct));
        var keys = await host.Database.QueryAsync("""SELECT "DedupKey" FROM jobs."BackgroundJobs" ORDER BY "DedupKey" """,
            row => row.GetString(0), ct);
        keys.Should().Equal(Enumerable.Range(77, 6).SelectMany(id => new[] { $"{id}:S1", $"{id}:S2" }));
        Assert.Equal(6, await host.Database.CountAsync("""SELECT COUNT(*) FROM "OutboxMessages" WHERE "Status" = 1 AND "Id" BETWEEN 77 AND 82""", ct));
    }

    [Fact]
    public async Task Postconfigured_publish_only_host_confirms_delivery_without_starting_intake()
    {
        var ct = TestContext.Current.CancellationToken;
        var setup = BrokerSetup(services =>
        {
            SubscribeS1AndS2(services);
            services.PostConfigure<BackgroundJobsOptions>(options => options.RunInProcess = false);
        }) with
        { StartsScheduler = false };
        await using var host = await FanOutHost.StartAsync(fixture, setup, ct);
        await host.InsertMessageAsync(new OutboxRow(45, "x.happened", 5), ct);
        Assert.True(await host.WaitForMessageAsync(45, row => row.Status == Sent, ct));

        await using var connection = await new ConnectionFactory { Uri = broker.Endpoint }.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        foreach (var queue in new[] { "outbox.S1.events", "outbox.S2.events" })
        {
            Assert.Equal(0u, await channel.ConsumerCountAsync(queue, ct));
            var retained = await channel.BasicGetAsync(queue, true, ct);
            Assert.NotNull(retained);
            Assert.Equal("45", retained.BasicProperties.MessageId);
        }
        Assert.Equal(0, await host.Database.CountAsync("""SELECT count(*) FROM jobs."BackgroundJobs" """, ct));
    }

    [Fact]
    public async Task Unresolved_tenant_is_parked_per_subscription_after_relay_confirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(fixture, BrokerSetup(SubscribeS1AndS2), ct);
        await host.InsertMessageAsync(new OutboxRow(100, "x.happened", 0), ct);
        Assert.True(await host.WaitForMessageAsync(100, row => row.Status == Sent, ct));

        await using var connection = await new ConnectionFactory { Uri = broker.Endpoint }.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        foreach (var queue in new[] { "outbox.S1.events.dlq", "outbox.S2.events.dlq" })
        {
            Assert.True(await JobsTestWait.UntilAsync(async () => await channel.MessageCountAsync(queue, ct) > 0, TimeSpan.FromSeconds(30), ct));
            var parked = await channel.BasicGetAsync(queue, true, ct);
            Assert.NotNull(parked);
            Assert.Equal("100", parked.BasicProperties.MessageId);
        }
        Assert.Equal(0, await host.Database.CountAsync("""SELECT count(*) FROM jobs."BackgroundJobs" """, ct));
    }

    [Fact]
    public async Task Broker_consumer_host_without_Jobs_refuses_to_start()
    {
        var ct = TestContext.Current.CancellationToken;
        var setup = BrokerSetup(SubscribeS1AndS2) with { JobsModule = false };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var host = await FanOutHost.StartAsync(fixture, setup, ct);
        });
        Assert.Contains(nameof(Endatix.Core.Abstractions.BackgroundJobs.IBackgroundJobQueue), failure.Message);
    }

    [Fact]
    public async Task Repeated_broker_publication_enqueues_each_subscriber_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(fixture, BrokerSetup(SubscribeS1AndS2), ct);
        await host.InsertMessageAsync(new OutboxRow(88, "x.happened", 5), ct);
        Assert.True(await host.WaitForMessageAsync(88, row => row.Status == Sent, ct));

        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>()
            .PublishAsync(new DeliveredMessage(88, "x.happened", "{}", 5), ct);
        await host.InsertMessageAsync(new OutboxRow(89, "x.happened", 5), ct);

        // Prefetch is one: the following marker passes each consumer only after the repeat was settled.
        Assert.True(await JobArrivedAsync(host, "89:S1", ct));
        Assert.True(await JobArrivedAsync(host, "89:S2", ct));
        var keys = await host.Database.QueryAsync("""SELECT "DedupKey" FROM jobs."BackgroundJobs" ORDER BY "DedupKey" """, row => row.GetString(0), ct);
        keys.Should().Equal("88:S1", "88:S2", "89:S1", "89:S2");
    }

    [Fact]
    public async Task Queue_for_absent_reporting_module_keeps_its_event()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(fixture, BrokerSetup(), ct);
        await host.InsertMessageAsync(new OutboxRow(301, "form.deleted", 5, """{"formId":1}"""), ct);
        Assert.True(await host.WaitForMessageAsync(301, row => row.Status == 1, ct));

        await using var connection = await new ConnectionFactory { Uri = broker.Endpoint }.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        Assert.Equal(1u, await channel.MessageCountAsync("outbox.ReportingSyncFormDeletion.events", ct));
        Assert.True(await JobArrivedAsync(host, "301:AudienceDeleteFormAudience", ct));
        await using var worker = new EndatixWebApplicationFactory(host.Database.ConnectionString, host.Database.Provider)
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Endatix:Outbox:Delivery", "Broker");
                builder.UseSetting("Endatix:Outbox:RunInProcess", "false");
                builder.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
                builder.UseSetting("ConnectionStrings:RabbitMq", broker.Endpoint.AbsoluteUri);
                builder.ConfigureTestServices(services => services.PostConfigure<BackgroundJobsOptions>(options => options.RunInProcess = true));
            });
        _ = worker.Services;
        Assert.True(await JobArrivedAsync(host, "301:ReportingSyncFormDeletion", ct));
    }

    private static Task<bool> JobArrivedAsync(FanOutHost host, string expected, CancellationToken token) =>
        JobsTestWait.UntilAsync(async () => (await host.Database.QueryAsync(
            """SELECT "DedupKey" FROM jobs."BackgroundJobs" WHERE "DedupKey" IS NOT NULL""",
            r => r.GetString(0), token)).Contains(expected), TimeSpan.FromSeconds(30), token);

    private static void SubscribeRestartProbes(IServiceCollection services)
    {
        services.AddOutboxJobSubscription("test.event", message => new SubscriberS1Payload(message.Id));
        services.AddOutboxJobSubscription("test.event", message => new SubscriberS2Payload(message.Id));
    }

    private FanOutHostSetup BrokerSetup(Action<IServiceCollection>? configure = null) => new(true, services =>
    {
        services.PostConfigure<BackgroundJobsOptions>(options => options.RunInProcess = true);
        (configure ?? SubscribeRestartProbes)(services);
    })
    {
        Settings = new Dictionary<string, string?>
        {
            ["Endatix:Outbox:Delivery"] = "Broker",
            ["Endatix:Outbox:RunInProcess"] = "true",
            ["Endatix:BackgroundJobs:RunInProcess"] = "true",
            ["Endatix:FeatureFlags:ReportingModule"] = "false",
            ["ConnectionStrings:RabbitMq"] = broker.Endpoint.AbsoluteUri,
            ["ConnectionStrings:RabbitMqManagement"] = ManagementEndpoint()
        }
    };

    private string ManagementEndpoint()
    {
        var endpoint = new UriBuilder(broker.Endpoint);
        return new UriBuilder(broker.Management.BaseAddress!) { UserName = endpoint.UserName, Password = endpoint.Password }.Uri.AbsoluteUri;
    }
}
