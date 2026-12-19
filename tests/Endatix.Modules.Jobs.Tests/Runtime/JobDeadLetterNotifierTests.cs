using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public sealed class JobDeadLetterNotifierTests
{
    private const long PROBE_JOB_ID = 7;
    private const string PROBE_JOB_TYPE = "Probe";

    [Fact]
    public async Task NotifyAsync_HandlersOfTheJobType_AreCalledWithTheRowsContextAndOthersAreNot()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        var other = Handler("Other");
        await using var services = Build(RowOf(PROBE_JOB_ID), mine, other);

        // Act
        await Notifier(services).NotifyAsync(PROBE_JOB_ID, PROBE_JOB_TYPE);

        // Assert
        await mine.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == PROBE_JOB_ID && job.TenantId == 3 && job.AttemptCount == 2),
            Arg.Any<CancellationToken>());
        await other.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_AHandlerThrows_TheOthersAreStillCalledAndNothingIsThrown()
    {
        // Arrange
        var failing = Handler(PROBE_JOB_TYPE);
        failing.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs<Task>(_ => throw new InvalidOperationException("down"));
        var second = Handler(PROBE_JOB_TYPE);
        await using var services = Build(RowOf(PROBE_JOB_ID), failing, second);

        // Act
        var act = () => Notifier(services).NotifyAsync(PROBE_JOB_ID, PROBE_JOB_TYPE);

        // Assert
        await act.Should().NotThrowAsync();
        await second.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_RowGone_CallsNoHandler()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        await using var services = Build(row: null, mine);

        // Act
        await Notifier(services).NotifyAsync(PROBE_JOB_ID, PROBE_JOB_TYPE);

        // Assert
        await mine.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_NoHandlerForTheJobType_DoesNotReadTheRow()
    {
        // Arrange
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        await using var services = Build(repository);

        // Act
        await Notifier(services).NotifyAsync(PROBE_JOB_ID, PROBE_JOB_TYPE);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().ReadJobAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_ReadingTheRowThrows_NothingIsThrown()
    {
        // Arrange
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.ReadJobAsync(new ReclaimableJob(PROBE_JOB_ID, PROBE_JOB_TYPE), Arg.Any<CancellationToken>())
            .Returns<Task<ClaimedJob?>>(_ => throw new TimeoutException("The database did not answer."));
        await using var services = Build(repository, Handler(PROBE_JOB_TYPE));

        // Act
        var act = () => Notifier(services).NotifyAsync(PROBE_JOB_ID, PROBE_JOB_TYPE);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task NotifyDeadLetteredAsync_FromTheScopeFactory_CallsTheHandlersInAScopeOfTheirOwn()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        await using var services = Build(RowOf(PROBE_JOB_ID), mine);

        // Act
        await services.GetRequiredService<IServiceScopeFactory>().NotifyDeadLetteredAsync(PROBE_JOB_ID, PROBE_JOB_TYPE, NullLogger.Instance);

        // Assert
        await mine.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyDeadLetteredAsync_NotifierCannotBeResolved_NothingIsThrown()
    {
        // Arrange
        await using var services = new ServiceCollection().BuildServiceProvider();

        // Act
        var act = () => services.GetRequiredService<IServiceScopeFactory>().NotifyDeadLetteredAsync(PROBE_JOB_ID, PROBE_JOB_TYPE, NullLogger.Instance);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void AddJobDeadLetterHandler_Handler_IsResolvedAmongTheDeadLetterHandlers()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddJobDeadLetterHandler<RecordingDeadLetterHandler>();

        // Assert
        using var provider = services.BuildServiceProvider();
        provider.GetServices<IJobDeadLetterHandler>().Should().ContainSingle()
            .Which.Should().BeOfType<RecordingDeadLetterHandler>();
    }

    private sealed class RecordingDeadLetterHandler : IJobDeadLetterHandler
    {
        public string JobType => PROBE_JOB_TYPE;

        public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static ClaimedJob RowOf(long jobId) =>
        new(jobId, PROBE_JOB_TYPE, 3, "{}", 3, null, JobStatus.DeadLettered, DeferCount: 1);

    private static IJobDeadLetterHandler Handler(string jobType)
    {
        var handler = Substitute.For<IJobDeadLetterHandler>();
        handler.JobType.Returns(jobType);
        return handler;
    }

    private static ServiceProvider Build(ClaimedJob? row, params IJobDeadLetterHandler[] handlers)
    {
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.ReadJobAsync(new ReclaimableJob(PROBE_JOB_ID, PROBE_JOB_TYPE), Arg.Any<CancellationToken>()).Returns(row);
        return Build(repository, handlers);
    }

    private static ServiceProvider Build(IBackgroundJobStateRepository repository, params IJobDeadLetterHandler[] handlers)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        services.AddSingleton<IJobExecutionContextResolver, JobRowExecutionContextResolver>();
        services.AddSingleton<JobsShutdownSignal>();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddScoped<JobDeadLetterNotifier>();
        foreach (var handler in handlers)
        {
            services.AddScoped(_ => handler);
        }

        return services.BuildServiceProvider();
    }

    private static JobDeadLetterNotifier Notifier(IServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<JobDeadLetterNotifier>();
}
