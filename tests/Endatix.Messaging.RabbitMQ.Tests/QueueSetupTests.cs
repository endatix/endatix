using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed class QueueSetupTests(RabbitMqFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EnsureAsync_NewQueue_DeclaresTheArgumentsTheReadmeLists()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();

        // Act
        await transport.EnsureAsync(new QueueDefinition(queue, 5), Cancellation);

        // Assert
        (await fixture.ReadArgumentsAsync(queue)).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["x-queue-type"] = "quorum",
            ["x-overflow"] = "reject-publish",
            ["x-delivery-limit"] = "5",
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = $"{queue}.dlq",
            ["x-dead-letter-strategy"] = "at-least-once"
        });
        (await fixture.ReadArgumentsAsync($"{queue}.dlq")).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["x-queue-type"] = "quorum",
            ["x-overflow"] = "reject-publish",
            ["x-delivery-limit"] = "-1"
        });
    }

    [Fact]
    public async Task VerifyAsync_QueuesDeclaredWithTheirShapes_AcceptsBoth()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        await transport.DeclareAsync(queue, QueueShape.WorkQueue(queue).Arguments(deliveryLimit: 0), QueueShape.DeadLetters.Arguments(0));
        var safety = transport.Product.GetRequiredService<QueueSafetyCheck>();

        // Act
        var verify = () => safety.VerifyAsync(queue, deliveryLimit: 0, Cancellation);

        // Assert
        await verify.Should().NotThrowAsync();
    }

    [Fact]
    public async Task EnsureAsync_QueueExistsWithOtherArguments_ThrowsNamingTheQueue()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        var unsafeArguments = RabbitMqTestTransport.WorkQueueArguments(queue, deliveryLimit: 2);
        unsafeArguments["x-overflow"] = "drop-head";
        await transport.DeclareAsync(queue, unsafeArguments, RabbitMqTestTransport.DeadLetterArguments());

        // Act
        var ensure = () => transport.EnsureAsync(new QueueDefinition(queue, 2), Cancellation);

        // Assert
        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage($"The queue '{queue}' already exists with other settings*");
        (await fixture.ReadArgumentsAsync(queue))["x-overflow"].Should().Be("drop-head");
    }

    [Fact]
    public async Task EnsureAsync_PolicyMakesTheDeclaredQueueUnsafe_Throws()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        await fixture.ControlAsync("set_policy", "--apply-to", "quorum_queues", queue, $"^{queue}$", """{"overflow":"drop-head"}""");

        // Act
        var ensure = () => transport.EnsureAsync(new QueueDefinition(queue, 2), Cancellation);

        // Assert
        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*overflow must be 'reject-publish' but is 'drop-head'*");
    }

    [Fact]
    public async Task EnsureAsync_PolicyOverridesTheDeliveryLimit_Throws()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 2);
        await fixture.SetPolicyAsync(queue, """{"delivery-limit":1}""");

        // Act
        var ensure = () => transport.EnsureAsync(new QueueDefinition(queue, 2), Cancellation);

        // Assert
        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*delivery-limit must be 2 but is 1*");
    }

    [Fact]
    public async Task EnsureAsync_UserMayNotCreateQueues_ThrowsNamingTheRight()
    {
        // Arrange
        await using var transport = fixture.Open();
        var worker = transport.Product.GetRequiredService<IQueueSetup>();

        // Act
        var ensure = () => worker.EnsureAsync(new QueueDefinition(TestMessages.NewQueue(), 2), Cancellation);

        // Assert
        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage("*needs the 'configure' right*");
    }
}
