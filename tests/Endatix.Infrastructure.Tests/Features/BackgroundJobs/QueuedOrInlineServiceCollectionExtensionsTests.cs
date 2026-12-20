using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Features.BackgroundJobs;

public sealed class QueuedOrInlineServiceCollectionExtensionsTests
{
    [Fact]
    public void AddQueuedOrInline_WithAJobQueue_ResolvesTheQueuedRunnerOverThatQueue()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        ServiceCollection services = new();
        services.AddSingleton(queue);
        services.AddQueuedOrInline<IRunner>(
            (_, jobs) => new QueuedRunner(jobs),
            _ => new InlineRunner());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var runner = scope.ServiceProvider.GetRequiredService<IRunner>();

        // Assert
        runner.Should().BeOfType<QueuedRunner>().Which.Queue.Should().BeSameAs(queue);
    }

    [Fact]
    public void AddQueuedOrInline_WithoutAJobQueue_ResolvesTheInlineRunner()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddQueuedOrInline<IRunner>(
            (_, jobs) => new QueuedRunner(jobs),
            _ => new InlineRunner());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var runner = scope.ServiceProvider.GetRequiredService<IRunner>();

        // Assert
        runner.Should().BeOfType<InlineRunner>();
    }

    private interface IRunner;

    private sealed record QueuedRunner(IBackgroundJobQueue Queue) : IRunner;

    private sealed record InlineRunner : IRunner;
}
