using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed partial class QueueShapeTests(RabbitMqFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void Arguments_WorkQueue_AreTheOnesTheReadmeLists()
    {
        // Act
        var arguments = QueueShape.WorkQueue("reporting").Arguments(deliveryLimit: 5);

        // Assert
        arguments.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-overflow"] = "reject-publish",
            ["x-delivery-limit"] = 5,
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = "reporting.dlq",
            ["x-dead-letter-strategy"] = "at-least-once"
        });
    }

    [Fact]
    public void Arguments_DeadLetters_AreTheOnesTheReadmeLists()
    {
        // Act
        var arguments = QueueShape.DeadLetters.Arguments(deliveryLimit: 5);

        // Assert
        arguments.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-overflow"] = "reject-publish",
            ["x-delivery-limit"] = -1
        });
    }

    [Fact]
    public async Task VerifyAsync_QueuesCreatedFromTheirShapes_AcceptsBoth()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        await transport.DeclareAsync(queue, QueueShape.WorkQueue(queue).Arguments(deliveryLimit: 0), QueueShape.DeadLetters.Arguments(0));

        // Act
        var verify = () => Safety(transport).VerifyAsync(queue, deliveryLimit: 0, Cancellation);

        // Assert
        await verify.Should().NotThrowAsync();
    }

    [Fact]
    public async Task VerifyAsync_QueuesImportedFromTheReadmeDefinitions_AcceptsBoth()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        var readme = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "RabbitMqReadme.md"), Cancellation);
        var snippet = DefinitionsSnippet().Match(readme);
        snippet.Success.Should().BeTrue("the README shows a definitions file with \"queues\"");
        await fixture.ImportDefinitionsAsync(snippet.Groups[1].Value.Replace("\"reporting", $"\"{queue}"));

        // Act
        var verify = () => Safety(transport).VerifyAsync(queue, deliveryLimit: 5, Cancellation);

        // Assert
        await verify.Should().NotThrowAsync();
    }

    [Fact]
    public async Task VerifyAsync_QueueHasAnotherDeliveryLimit_ThrowsNamingBothLimits()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 3);

        // Act
        var verify = () => Safety(transport).VerifyAsync(queue, deliveryLimit: 2, Cancellation);

        // Assert
        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage($"The queue '{queue}'*delivery-limit must be 2 but is 3*");
    }

    [Fact]
    public async Task VerifyAsync_PolicyOverridesTheDeliveryLimit_Throws()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 2);
        await fixture.SetPolicyAsync(queue, """{"delivery-limit":1}""");

        // Act
        var verify = () => Safety(transport).VerifyAsync(queue, deliveryLimit: 2, Cancellation);

        // Assert
        await verify.Should().ThrowAsync<InvalidOperationException>().WithMessage("*delivery-limit must be 2 but is 1*");
    }

    private static QueueSafetyCheck Safety(RabbitMqTestTransport transport) => transport.Product.GetRequiredService<QueueSafetyCheck>();

    [GeneratedRegex("```json\\r?\\n(\\{\\s*\"queues\".*?)```", RegexOptions.Singleline)]
    private static partial Regex DefinitionsSnippet();
}
