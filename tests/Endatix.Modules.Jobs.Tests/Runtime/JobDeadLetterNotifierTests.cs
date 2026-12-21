using System.Diagnostics;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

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
        using var provider = services.BuildServiceProvider(_scoped);
        using var scope = provider.CreateScope();
        provider.GetKeyedServices<Func<IServiceProvider, IJobDeadLetterHandler>>(PROBE_JOB_TYPE).Should().ContainSingle()
            .Which(scope.ServiceProvider).Should().BeOfType<RecordingDeadLetterHandler>();
        provider.GetKeyedServices<Func<IServiceProvider, IJobDeadLetterHandler>>("Other").Should().BeEmpty();
    }

    [Fact]
    public async Task NotifyAsync_AnotherJobTypesHandlerCannotBeBuilt_TheJobTypesOwnHandlersAreStillCalled()
    {
        // Arrange
        var mine = Handler(PROBE_JOB_TYPE);
        var services = Services(RowOf(PROBE_JOB_ID), mine);
        Func<IServiceProvider, IJobDeadLetterHandler> unbuildable = _ => throw new InvalidOperationException("A dependency is missing.");
        services.AddKeyedSingleton("Other", unbuildable);
        await using var provider = services.BuildServiceProvider(_scoped);

        // Act
        await Notifier(provider).NotifyAsync(_probeJob);

        // Assert
        await mine.Handler.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NotifyAsync_AHandlerCannotBeBuilt_TheJobTypesOtherHandlersAreStillCalled()
    {
        // Arrange
        var services = Services(RowOf(PROBE_JOB_ID));
        services.AddSingleton<DeadLetterCalls>();
        services.AddScoped<ScopeMarker>();
        services.AddJobDeadLetterHandler<UnbuildableDeadLetterHandler, ProbePayload>();
        services.AddJobDeadLetterHandler<FirstMarkingDeadLetterHandler, ProbePayload>();
        await using var provider = services.BuildServiceProvider(_scoped);

        // Act
        await Notifier(provider).NotifyAsync(_probeJob);

        // Assert
        provider.GetRequiredService<DeadLetterCalls>().Scopes.Should().ContainSingle();
    }

    [Fact]
    public async Task NotifyAsync_TwoHandlers_EachIsBuiltInAScopeOfItsOwn()
    {
        // Arrange
        var services = Services(RowOf(PROBE_JOB_ID));
        services.AddSingleton<DeadLetterCalls>();
        services.AddScoped<ScopeMarker>();
        services.AddJobDeadLetterHandler<FirstMarkingDeadLetterHandler, ProbePayload>();
        services.AddJobDeadLetterHandler<SecondMarkingDeadLetterHandler, ProbePayload>();
        await using var provider = services.BuildServiceProvider(_scoped);

        // Act
        await Notifier(provider).NotifyAsync(_probeJob);

        // Assert
        var scopes = provider.GetRequiredService<DeadLetterCalls>().Scopes;
        scopes.Should().HaveCount(2).And.OnlyHaveUniqueItems();
    }

    private sealed class DeadLetterCalls
    {
        public List<ScopeMarker> Scopes { get; } = [];
    }

    private sealed class ScopeMarker;

    private sealed class UnbuildableDeadLetterHandler : IJobDeadLetterHandler
    {
        public UnbuildableDeadLetterHandler() => throw new InvalidOperationException("A dependency is missing.");

        public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FirstMarkingDeadLetterHandler(ScopeMarker scope, DeadLetterCalls calls) : IJobDeadLetterHandler
    {
        public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken)
        {
            calls.Scopes.Add(scope);
            return Task.CompletedTask;
        }
    }

    private sealed class SecondMarkingDeadLetterHandler(ScopeMarker scope, DeadLetterCalls calls) : IJobDeadLetterHandler
    {
        public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken)
        {
            calls.Scopes.Add(scope);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task NotifyAsync_AHandlerRunsPastTheJobTypesMaxRuntime_IsCancelledAndTheNextIsStillCalled()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var hanging = Handler(PROBE_JOB_TYPE);
        var called = new TaskCompletionSource();
        hanging.Handler.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(call =>
        {
            called.SetResult();
            return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
        });
        var next = Handler(PROBE_JOB_TYPE);
        var services = Services(RowOf(PROBE_JOB_ID), hanging, next);
        services.AddKeyedSingleton<TimeProvider>(QuartzRegistration.SchedulerName, clock);
        var log = new RecordingLogger<JobDeadLetterNotifier>();
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<JobDeadLetterNotifier>>(log);
        await using var provider = services.BuildServiceProvider(_scoped);
        var maxRuntime = provider.GetRequiredService<JobTypePolicies>().For(PROBE_JOB_TYPE).MaxRuntime;

        // Act
        var notifying = Notifier(provider).NotifyAsync(_probeJob);
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        clock.Advance(maxRuntime);
        await notifying.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Assert
        await next.Handler.Received(1).OnDeadLetteredAsync(
            Arg.Any<BackgroundJobContext>(), Arg.Is<CancellationToken>(token => !token.IsCancellationRequested));
        log.Entries.Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, string Message)>(entry =>
                entry.Level == LogLevel.Error && entry.Message.Contains("ran past the job type's runtime ceiling"));
    }

    [Fact]
    public async Task NotifyAsync_RowCarriesATrace_HandlerRunsInsideThatTrace()
    {
        // Arrange
        const string TRACE_ID = "4bf92f3577b34da6a3ce929d0e0e4736";
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackgroundJobsTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var mine = Handler(PROBE_JOB_TYPE);
        string? traceSeen = null;
        mine.Handler.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(_ =>
        {
            traceSeen = Activity.Current?.TraceId.ToHexString();
            return Task.CompletedTask;
        });
        await using var services = Build(RowOf(PROBE_JOB_ID) with { TraceId = $"00-{TRACE_ID}-00f067aa0ba902b7-01" }, mine);

        // Act
        await Notifier(services).NotifyAsync(_probeJob);

        // Assert
        traceSeen.Should().Be(TRACE_ID);
    }

    [Fact]
    public async Task NotifyAsync_AHandlerThrows_TheDeadLetterActivityEndsInError()
    {
        // Arrange
        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BackgroundJobsTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (stopped)
                {
                    stopped.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        var failing = Handler(PROBE_JOB_TYPE);
        failing.Handler.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken)
            .ReturnsForAnyArgs<Task>(_ => throw new InvalidOperationException("down"));
        await using var services = Build(RowOf(PROBE_JOB_ID), failing);

        // Act
        await Notifier(services).NotifyAsync(_probeJob);

        // Assert
        Activity[] mine;
        lock (stopped)
        {
            mine = [.. stopped.Where(activity =>
                activity.OperationName == "background_job.dead_letter" && Equals(activity.GetTagItem("endatix.job.id"), PROBE_JOB_ID))];
        }

        mine.Should().ContainSingle().Which.Status.Should().Be(ActivityStatusCode.Error);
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
        services.AddSingleton(Options.Create(new BackgroundJobsOptions()));
        services.AddSingleton<JobTypeDefaults>();
        services.AddSingleton<JobTypePolicies>();
        services.AddKeyedSingleton(QuartzRegistration.SchedulerName, TimeProvider.System);
        foreach (var (jobType, handler) in handlers)
        {
            Func<IServiceProvider, IJobDeadLetterHandler> build = _ => handler;
            services.AddKeyedSingleton(jobType, build);
        }

        return services;
    }

    private static JobDeadLetterNotifier Notifier(IServiceProvider services) =>
        services.CreateScope().ServiceProvider.GetRequiredService<JobDeadLetterNotifier>();
}
