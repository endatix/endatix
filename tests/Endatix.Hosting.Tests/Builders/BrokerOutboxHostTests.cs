using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Hosting.Builders;
using Endatix.Hosting.Outbox;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Hosting.Tests.Builders;

public sealed class BrokerOutboxHostTests
{
    [Fact]
    public async Task StartAsync_PartialLocalTopicSet_RefusesBeforeConsuming()
    {
        var token = TestContext.Current.CancellationToken;
        var transport = Substitute.For<IMessageTransport>();
        var registry = Substitute.For<IMessageTopology>();
        registry.All.Returns([new Subscription(OutboxTopology.Queue(Payload.JobType), ["a", "b"])]);
        var services = new ServiceCollection();
        services.AddOutboxJobSubscription("a", row => new Payload(row.Id));
        services.AddSingleton(registry);
        services.AddSingleton(transport);
        await using var provider = services.BuildServiceProvider();
        await using var host = Host(provider, new ConfigurationBuilder().Build());

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(token));

        Assert.Empty(transport.ReceivedCalls());
    }

    [Fact]
    public async Task StartAsync_RelayAndExecutionDisabled_DoesNotResolveTransport()
    {
        var token = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddSingleton<OutboxSubscriptions>();
        services.PostConfigure<BackgroundJobsOptions>(options => options.RunInProcess = false);
        services.AddSingleton(Substitute.For<IMessageTopology>());
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Endatix:Outbox:RunInProcess"] = "false",
            ["Endatix:BackgroundJobs:RunInProcess"] = "false"
        }).Build();
        await using var host = Host(provider, config);

        await host.StartAsync(token);
        await host.StartedAsync(token);

        await host.StopAsync(token);
    }

    [Theory]
    [InlineData("event.*")]
    [InlineData("#")]
    public void AddOutboxBroker_WildcardSubscription_RejectsBeforeDeclaration(string topic)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Endatix:Outbox:Subscriptions:Listener:0"] = topic
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<OutboxSubscriptions>();
        services.AddOutboxBroker(config);
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IMessageTopology>());
    }

    private static BrokerOutboxHost Host(IServiceProvider provider, IConfiguration config) =>
        new(provider, Microsoft.Extensions.Options.Options.Create(new OutboxDeliveryOptions { Delivery = OutboxDeliveryMode.Broker }), config);

    private sealed record Payload(long Id) : IBackgroundJobPayload
    {
        public static string JobType => "Listener";
    }
}
