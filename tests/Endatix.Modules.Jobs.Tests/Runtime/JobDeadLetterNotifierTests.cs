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
    private static readonly ReclaimableJob _probeJob = new(PROBE_JOB_ID, PROBE_JOB_TYPE);
    private static readonly ServiceProviderOptions _scoped = new() { ValidateScopes = true };

    [Fact]
    public async Task NotifyAsync_HandlersOfTheJobType_AreCalledWithTheRowsContextAndOthersAreNot()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        var other = Handler("Other");
        await using var services = Build(RowOf(PROBE_JOB_ID), mine, other);

        // Act
        await Notifier(services).NotifyAsync(_probeJob);

        // Assert
        await mine.Handler.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == PROBE_JOB_ID && job.TenantId == 3 && job.AttemptCount == 2),
            Arg.Any<CancellationToken>());
        await other.Handler.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_AHandlerThrows_TheOthersAreStillCalledAndNothingIsThrown()
    {
        // Arrange
        var failing = Handler(PROBE_JOB_TYPE);
        failing.Handler.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs<Task>(_ => throw new InvalidOperationException("down"));
        var second = Handler(PROBE_JOB_TYPE);
        await using var services = Build(RowOf(PROBE_JOB_ID), failing, second);

        // Act
        var act = () => Notifier(services).NotifyAsync(_probeJob);

        // Assert
        await act.Should().NotThrowAsync();
        await second.Handler.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_HostStopping_ReadsTheRowAndEveryHandlerGetsTheCancelledToken()
    {
        // Arrange
        var stopped = Handler(PROBE_JOB_TYPE);
        stopped.Handler.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs<Task>(_ => throw new OperationCanceledException());
        var second = Handler(PROBE_JOB_TYPE);
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.ReadJobAsync(_probeJob, Arg.Is<CancellationToken>(token => !token.IsCancellationRequested)).Returns(RowOf(PROBE_JOB_ID));
        await using var services = Build(repository, stopped, second);
        services.GetRequiredService<JobsShutdownSignal>().Raise();

        // Act
        var act = () => Notifier(services).NotifyAsync(_probeJob);

        // Assert
        await act.Should().NotThrowAsync();
        await second.Handler.Received(1).OnDeadLetteredAsync(
            Arg.Any<BackgroundJobContext>(), Arg.Is<CancellationToken>(token => token.IsCancellationRequested));
    }

    [Fact]
    public async Task NotifyAsync_JobOnlyDeferred_HandlerSeesNoAttemptSpent()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        await using var services = Build(RowOf(PROBE_JOB_ID) with { AttemptCount = 1, DeferCount = 1 }, mine);

        // Act
        await Notifier(services).NotifyAsync(_probeJob);

        // Assert
        await mine.Handler.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.AttemptCount == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_RowGone_CallsNoHandler()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        await using var services = Build(row: null, mine);

        // Act
        await Notifier(services).NotifyAsync(_probeJob);

        // Assert
        await mine.Handler.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_NoHandlerForTheJobType_DoesNotReadTheRow()
    {
        // Arrange
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        await using var services = Build(repository);

        // Act
        await Notifier(services).NotifyAsync(_probeJob);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().ReadJobAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyDeadLetteredAsync_ReadingTheRowThrows_NothingIsThrown()
    {
        // Arrange
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.ReadJobAsync(_probeJob, Arg.Any<CancellationToken>())
            .Returns<Task<ClaimedJob?>>(_ => throw new TimeoutException("The database did not answer."));
        await using var services = Build(repository, Handler(PROBE_JOB_TYPE));

        // Act
        var act = () => services.GetRequiredService<IServiceScopeFactory>().NotifyDeadLetteredAsync(_probeJob, NullLogger.Instance);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task NotifyDeadLetteredAsync_FromTheScopeFactory_CallsTheHandlersInANewScope()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        await using var services = Build(RowOf(PROBE_JOB_ID), mine);

        // Act
        await services.GetRequiredService<IServiceScopeFactory>().NotifyDeadLetteredAsync(_probeJob, NullLogger.Instance);

        // Assert
        await mine.Handler.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyDeadLetteredAsync_NotifierCannotBeResolved_NothingIsThrown()
    {
        // Arrange
        await using var services = new ServiceCollection().BuildServiceProvider();

        // Act
        var act = () => services.GetRequiredService<IServiceScopeFactory>().NotifyDeadLetteredAsync(_probeJob, NullLogger.Instance);

        // Assert
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void AddJobDeadLetterHandler_Handler_IsResolvedOnlyForItsPayloadsJobType()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddJobDeadLetterHandler<RecordingDeadLetterHandler, ProbePayload>();

        // Assert
        using var provider = services.BuildServiceProvider();
        provider.GetKeyedServices<IJobDeadLetterHandler>(PROBE_JOB_TYPE).Should().ContainSingle()
            .Which.Should().BeOfType<RecordingDeadLetterHandler>();
        provider.GetKeyedServices<IJobDeadLetterHandler>("Other").Should().BeEmpty();
    }

    [Fact]
    public async Task NotifyAsync_AnotherJobTypesHandlerCannotBeBuilt_TheJobTypesOwnHandlersAreStillCalled()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        var services = Services(RowOf(PROBE_JOB_ID), mine);
        services.AddKeyedScoped<IJobDeadLetterHandler>("Other", (_, _) => throw new InvalidOperationException("A dependency is missing."));
        await using var provider = services.BuildServiceProvider(_scoped);

        // Act
        await Notifier(provider).NotifyAsync(_probeJob);

        // Assert
        await mine.Handler.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    private sealed record ProbePayload : IBackgroundJobPayload
    {
        public static string JobType => PROBE_JOB_TYPE;
    }

    private sealed class RecordingDeadLetterHandler : IJobDeadLetterHandler
    {
        public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static ClaimedJob RowOf(long jobId) =>
        new(jobId, PROBE_JOB_TYPE, 3, "{}", 3, null, JobStatus.DeadLettered, DeferCount: 1);

    private static (string JobType, IJobDeadLetterHandler Handler) Handler(string jobType) =>
        (jobType, Substitute.For<IJobDeadLetterHandler>());

    private static ServiceProvider Build(ClaimedJob? row, params (string JobType, IJobDeadLetterHandler Handler)[] handlers) =>
        Services(row, handlers).BuildServiceProvider(_scoped);

    private static ServiceProvider Build(IBackgroundJobStateRepository repository, params (string JobType, IJobDeadLetterHandler Handler)[] handlers) =>
        Services(repository, handlers).BuildServiceProvider(_scoped);

    private static ServiceCollection Services(ClaimedJob? row, params (string JobType, IJobDeadLetterHandler Handler)[] handlers)
    {
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.ReadJobAsync(_probeJob, Arg.Any<CancellationToken>()).Returns(row);
        return Services(repository, handlers);
    }

    private static ServiceCollection Services(IBackgroundJobStateRepository repository, params (string JobType, IJobDeadLetterHandler Handler)[] handlers)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        services.AddSingleton<IJobExecutionContextResolver, JobRowExecutionContextResolver>();
        services.AddSingleton<JobsShutdownSignal>();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddScoped<JobDeadLetterNotifier>();
        foreach (var (jobType, handler) in handlers)
        {
            services.AddKeyedScoped(jobType, (_, _) => handler);
        }

        return services;
    }

    private static JobDeadLetterNotifier Notifier(IServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<JobDeadLetterNotifier>();
}
