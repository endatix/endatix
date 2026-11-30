using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Messaging.Tests;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Endatix.IntegrationTests;

[Collection(nameof(RestLaneJobsTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class BrokerOutboxFanOutTests(DbIntegrationFixture fixture, RabbitMqFixture broker) : IClassFixture<RabbitMqFixture>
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
    public async Task Queue_for_absent_reporting_module_keeps_its_event()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(fixture, BrokerSetup(), ct);
        await host.InsertMessageAsync(new OutboxRow(301, "form.deleted", 5, """{"formId":1}"""), ct);
        Assert.True(await host.WaitForMessageAsync(301, row => row.Status == 1, ct));

        await using var connection = await new ConnectionFactory { Uri = broker.Endpoint }.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        var message = await channel.BasicGetAsync("outbox.ReportingSyncFormDeletion", false, ct);
        Assert.NotNull(message);
        Assert.Equal("301", System.Text.Encoding.UTF8.GetString(message.Body.Span));
        Assert.Equal("301", message.BasicProperties.MessageId);
    }

    private FanOutHostSetup BrokerSetup() => new(true, services =>
    {
        services.AddOutboxJobSubscription("test.event", message => new OutboxFanOutTests.SubscriberS1Payload(message.Id));
        services.AddOutboxJobSubscription("test.event", message => new OutboxFanOutTests.SubscriberS2Payload(message.Id));
    })
    {
        Settings = new Dictionary<string, string?>
        {
            ["Endatix:Outbox:Delivery"] = "Broker",
            ["Endatix:Outbox:RunInProcess"] = "true",
            ["Endatix:Outbox:Subscriptions:S1:0"] = "test.event",
            ["Endatix:Outbox:Subscriptions:S2:0"] = "test.event",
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
