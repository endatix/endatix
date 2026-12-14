using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

/// <summary>
/// Work registered with an <see cref="IOutboxWorkFilter{TWork}"/>: the relay asks the filter, in its own scope, before
/// it enqueues the work's job, and inline delivery runs the work without asking.
/// </summary>
public sealed partial class OutboxWorkTests
{
    private const string RunPayload = """{"tenantId":"11","work":"run"}""";

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task PublishAsync_Filter_EnqueuesOnlyWhenTheFilterSaysTheWorkIsNeeded(bool needed, int expectedJobs)
    {
        // Arrange
        var filter = new FilterStub(_ => Task.FromResult(needed));
        using var provider = BuildFiltered(filter);

        // Act
        await PublishAsync(provider, new OutboxMessageStub(MessageId, "x.happened", RunPayload, TenantA));

        // Assert
        _enqueued.Select(request => request.DedupKey)
            .Should().Equal(Enumerable.Repeat($"{MessageId}:{WorkStub.JobType}", expectedJobs));
        filter.AskedFor.Should().Equal(TenantA);
    }

    [Fact]
    public async Task PublishAsync_FilterThrows_EnqueuesTheJobSoItFailsOnItsOwn()
    {
        // Arrange
        using var provider = BuildFiltered(new FilterStub(_ => throw new InvalidOperationException("settings read failed")));

        // Act
        await PublishAsync(provider, new OutboxMessageStub(MessageId, "x.happened", RunPayload, TenantA));

        // Assert
        _enqueued.Should().ContainSingle().Which.JobType.Should().Be(WorkStub.JobType);
    }

    [Fact]
    public async Task PublishAsync_RelayCancelledDuringTheFilter_ThrowsSoTheRelayStops()
    {
        // Arrange
        using var relay = new CancellationTokenSource();
        using var provider = BuildFiltered(new FilterStub(async _ =>
        {
            await relay.CancelAsync();
            throw new OperationCanceledException(relay.Token);
        }));

        using var scope = provider.CreateScope();
        var publisher = scope.ServiceProvider.GetRequiredService<JobQueueIntegrationEventPublisher>();

        // Act
        var publish = () => publisher.PublishAsync(
            new OutboxMessageStub(MessageId, "x.happened", RunPayload, TenantA), relay.Token);

        // Assert
        await publish.Should().ThrowAsync<OperationCanceledException>();
        _enqueued.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_FilterTimesOutWhileTheRelayRuns_EnqueuesTheJobAndLogsTheFilterFailure()
    {
        // Arrange
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggers = Substitute.For<ILoggerFactory>();
        loggers.CreateLogger(Arg.Any<string>()).Returns(logger);
        using var provider = BuildFiltered(
            new FilterStub(_ => throw new TaskCanceledException("settings read timed out")),
            services => services.AddSingleton(loggers));

        // Act
        await PublishAsync(provider, new OutboxMessageStub(MessageId, "x.happened", RunPayload, TenantA));

        // Assert
        _enqueued.Should().ContainSingle().Which.JobType.Should().Be(WorkStub.JobType);
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => ((EventId)call.GetArguments()[1]!).Name)
            .Should().Equal("OutboxWorkFilterFailed");
    }

    [Fact]
    public async Task PublishAsync_FilterAndInline_RunsTheWorkWithoutAskingTheFilter()
    {
        // Arrange
        var filter = new FilterStub(_ => Task.FromResult(false));
        using var provider = BuildFiltered(filter);
        using var scope = provider.CreateScope();

        // Act
        await scope.ServiceProvider.GetRequiredService<CompositeIntegrationEventPublisher>().PublishAsync(
            new OutboxMessageStub(MessageId, "x.happened", RunPayload, TenantA),
            TestContext.Current.CancellationToken);

        // Assert
        scope.ServiceProvider.GetRequiredService<WorkStub>().Ran.Should().BeTrue();
        filter.AskedFor.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_FilterRegisteredByHandNextToOnlyWhen_IsNotAsked()
    {
        // Arrange
        var filter = new FilterStub(_ => Task.FromResult(false));
        using var provider = Build(
            addMore: services => services.AddScoped<IOutboxWorkFilter<WorkStub>>(_ => filter),
            onlyWhen: WorkStub.MayNeedWork);

        // Act
        await PublishAsync(provider, new OutboxMessageStub(MessageId, "x.happened", RunPayload, TenantA));

        // Assert
        _enqueued.Should().ContainSingle().Which.JobType.Should().Be(WorkStub.JobType);
        filter.AskedFor.Should().BeEmpty();
    }

    [Fact]
    public void AddOutboxWork_FilterTwice_ThrowsSoTheWorkRunsOnce()
    {
        // Arrange
        var services = new ServiceCollection().AddOutboxWork<WorkStub, FilterStub>();

        // Act
        var registerAgain = () => services.AddOutboxWork<WorkStub, FilterStub>();

        // Assert
        registerAgain.Should().Throw<InvalidOperationException>();
        services.Should().ContainSingle(descriptor => descriptor.ServiceType == typeof(IOutboxWorkFilter<WorkStub>));
    }

    private ServiceProvider BuildFiltered(FilterStub filter, Action<IServiceCollection>? addMore = null) =>
        BuildWith(
            services => services.AddOutboxWork<WorkStub, FilterStub>(Defaults),
            services =>
            {
                services.Replace(ServiceDescriptor.Scoped<IOutboxWorkFilter<WorkStub>>(_ => filter));
                addMore?.Invoke(services);
            });

    /// <summary>Answers with <c>answer</c> and records the tenant of every question.</summary>
    internal sealed class FilterStub(Func<long, Task<bool>> answer) : IOutboxWorkFilter<WorkStub>
    {
        public FilterStub()
            : this(_ => Task.FromResult(true))
        {
        }

        public List<long> AskedFor { get; } = [];

        public Task<bool> MayNeedWorkAsync(IOutboxMessage message, long tenantId, CancellationToken cancellationToken)
        {
            AskedFor.Add(tenantId);
            return answer(tenantId);
        }
    }
}
