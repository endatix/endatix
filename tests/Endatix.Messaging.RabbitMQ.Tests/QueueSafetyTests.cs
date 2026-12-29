using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed class QueueSafetyTests(RabbitMqFixture fixture)
{
    private const string UNSET = "";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static Task<IAsyncDisposable> StartAsync(IMessageConsumer consumer, string queue) =>
        consumer.ConsumeAsync(new(queue, 1, TestMessages.Patience), (_, _) => Task.FromResult(Outcome.Done), Cancellation);

    [Theory]
    [InlineData("x-overflow", "drop-head", "overflow must be 'reject-publish' but is 'drop-head'")]
    [InlineData("x-overflow", UNSET, "overflow must be 'reject-publish' but is not set")]
    [InlineData("x-dead-letter-exchange", "amq.fanout", "dead-letter-exchange must be '' but is 'amq.fanout'")]
    [InlineData("x-dead-letter-routing-key", "elsewhere", "but is 'elsewhere'")]
    [InlineData("x-dead-letter-strategy", "at-most-once", "dead-letter-strategy must be 'at-least-once' but is 'at-most-once'")]
    [InlineData("x-delivery-limit", -1, "delivery-limit must not be unlimited")]
    [InlineData("x-expires", 600_000, "expires must not be set")]
    public async Task Consume_WorkQueueCanLoseMessages_RefusesToStart(string argument, object value, string problem)
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        var arguments = With(RabbitMqTestTransport.WorkQueueArguments(queue, deliveryLimit: 2), argument, value);
        await transport.DeclareAsync(queue, arguments, RabbitMqTestTransport.DeadLetterArguments());

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"The queue '{queue}' can lose messages*{problem}*");
    }

    [Theory]
    [InlineData("x-overflow", "drop-head", "overflow must be 'reject-publish' but is 'drop-head'")]
    [InlineData("x-delivery-limit", 20, "delivery-limit must be -1")]
    [InlineData("x-delivery-limit", UNSET, "delivery-limit must be -1")]
    [InlineData("x-message-ttl", 600_000, "message-ttl must not be set")]
    public async Task Consume_DeadLetterQueueCanLoseMessages_RefusesToStart(string argument, object value, string problem)
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        var arguments = With(RabbitMqTestTransport.DeadLetterArguments(), argument, value);
        await transport.DeclareAsync(queue, RabbitMqTestTransport.WorkQueueArguments(queue, deliveryLimit: 2), arguments);

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"The queue '{queue}.dlq' can lose messages*{problem}*");
    }

    [Theory]
    [InlineData("set_policy")]
    [InlineData("set_operator_policy")]
    public async Task Consume_PolicyMakesASafeQueueUnsafe_RefusesToStart(string command)
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await fixture.ControlAsync(command, "--apply-to", "quorum_queues", queue, $"^{queue}$", """{"overflow":"drop-head"}""");

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*overflow must be 'reject-publish' but is 'drop-head'*");
    }

    [Fact]
    public async Task Consume_ClassicQueue_RefusesToStart()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        await transport.DeclareAsync(queue, new() { ["x-queue-type"] = "classic" }, RabbitMqTestTransport.DeadLetterArguments());

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*it must be a quorum queue but is 'classic'*");
    }

    [Fact]
    public async Task Consume_NoDeadLetterQueue_RefusesToStart()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        await transport.DeclareAsync(queue, RabbitMqTestTransport.WorkQueueArguments(queue, deliveryLimit: 2), deadLetterArguments: null);

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{queue}.dlq': it does not exist.");
    }

    [Fact]
    public async Task Consume_NoWorkQueue_RefusesToStartNamingIt()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{queue}': it does not exist.");
    }

    [Fact]
    public async Task Redrive_NoWorkQueue_RefusesNamingIt()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();

        // Act
        var redrive = () => transport.RedriveAsync(queue, Cancellation);

        // Assert
        await redrive.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{queue}': it does not exist.");
    }

    [Fact]
    public async Task Consume_WorkQueueName251Bytes_Starts()
    {
        // Arrange
        await using var transport = fixture.Open();
        var prefix = TestMessages.NewQueue();
        var queue = prefix + new string('n', 251 - prefix.Length);
        await transport.CreateQueueAsync(new(queue, 2), Cancellation);

        // Act
        var start = () => StartAsync(transport, queue);

        // Assert
        await using var consumer = (await start.Should().NotThrowAsync()).Subject;
    }

    [Fact]
    public async Task ConsumeCountAndRedrive_UserWithTheReadmeGrantForOneQueue_Succeed()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishToQueueAsync($"{queue}.dlq", new(), TestMessages.Body("1"));
        var user = $"scoped-{Guid.NewGuid():N}";
        await fixture.ControlAsync("add_user", user, "password");
        await fixture.ControlAsync("set_permissions", user, "^$", "^amq\\.default$", $"^{queue}(\\.dlq)?$");
        await fixture.ControlAsync("set_user_tags", user, "management");
        var settings = fixture.Settings;
        settings["Endatix:Messaging:RabbitMq:ConnectionString"] = fixture.ConnectionString(user, "password");
        await using var product = fixture.CreateProduct(settings);
        var deadLetters = product.GetRequiredService<IDeadLetterAdmin>();

        // Act
        await (await StartAsync(product.GetRequiredService<IMessageConsumer>(), queue)).DisposeAsync();
        var counted = await deadLetters.CountAsync(queue, Cancellation);
        var moved = await deadLetters.RedriveAsync(queue, Cancellation);

        // Assert
        counted.Should().Be(1);
        moved.Should().Be(1);
    }

    [Fact]
    public async Task Redrive_WorkQueueCanLoseMessages_LeavesTheDeadLetters()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        var arguments = With(RabbitMqTestTransport.WorkQueueArguments(queue, deliveryLimit: 2), "x-overflow", "drop-head");
        await transport.DeclareAsync(queue, arguments, RabbitMqTestTransport.DeadLetterArguments());
        await transport.PublishToQueueAsync($"{queue}.dlq", new(), TestMessages.Body("1"));

        // Act
        var redrive = () => transport.RedriveAsync(queue, Cancellation);

        // Assert
        await redrive.Should().ThrowAsync<InvalidOperationException>();
        (await transport.CountAsync(queue, Cancellation)).Should().Be(1);
    }

    [Fact]
    public async Task Consume_UserMayNotReadTheManagementApi_SaysWhichTagIsMissing()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var user = $"untagged-{Guid.NewGuid():N}";
        await fixture.AddUserAsync(user, "password");
        var settings = fixture.Settings;
        settings["Endatix:Messaging:RabbitMq:ConnectionString"] = fixture.ConnectionString(user, "password");
        await using var product = fixture.CreateProduct(settings);

        // Act
        var start = () => StartAsync(product.GetRequiredService<IMessageConsumer>(), queue);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("Cannot check the RabbitMQ version:*'management' tag*");
    }

    private static Dictionary<string, object?> With(Dictionary<string, object?> arguments, string argument, object value)
    {
        arguments.Remove(argument);
        if (value is not UNSET)
        {
            arguments[argument] = value;
        }
        return arguments;
    }
}
