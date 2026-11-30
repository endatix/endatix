using Endatix.Messaging.RabbitMQ;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqStartupTests(RabbitMqFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Subscription _queue = new($"subscriber-{Guid.NewGuid():N}", ["event"]);
    private static readonly Envelope _event = new("1", "event", "1", new Dictionary<string, string>());

    [Theory]
    [InlineData("set_policy")]
    [InlineData("set_operator_policy")]
    public async Task Declare_OverflowPolicyOverridesSafeArgument_RefusesToRelay(string command)
    {
        // Arrange
        var policy = await fixture.Broker.ExecAsync(["rabbitmqctl", command, "--apply-to", "quorum_queues",
            _queue.Queue, $"^{_queue.Queue}$", """{"overflow":"drop-head"}"""], Token);
        Assert.Equal(0, policy.ExitCode);
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);

        // Act / Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => relay.DeclareAsync([_queue], Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => relay.PublishAsync(_event, Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Declare_ManagementReadFails_RefusesToRelay(bool reachable)
    {
        // Arrange: reachable without authentication, or no listener.
        using var client = new HttpClient { BaseAddress = reachable ? fixture.Management.BaseAddress : new Uri("http://127.0.0.1:1/api/") };
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: client);

        // Act / Assert
        await Assert.ThrowsAsync<HttpRequestException>(() => relay.DeclareAsync([_queue], Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => relay.PublishAsync(_event, Token));
    }
}
