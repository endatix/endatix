using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>Which defers give their attempt back: only one at least the minimum retry distance ahead.</summary>
public sealed partial class BackgroundJobExecutionTests
{
    [Fact]
    public async Task Execute_HandlerKeepsDeferringToJustAfterNow_SpendsEveryAttemptAndDeadLetters()
    {
        // Arrange — a handler that reads a Retry-After of zero, say, and defers a millisecond ahead on every run.
        var deadLetteredOn = new List<int>();
        var defersWritten = 0;

        // Act
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var repository = LandingRepository(attempt);
            await using var provider = OutcomeServices(repository, new JobOutcome.Defer(_outcomeNow.AddMilliseconds(1)));
            await RunAsync(provider, JobTriggerFiringOf(JobId));
            defersWritten += repository.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(repository.TryDeferAsync));
            if (provider.GetRequiredService<IJobMetrics>().ReceivedCalls().Any(call =>
                    call.GetArguments() is [JobLifecycleEvent.DeadLettered, ..]))
            {
                deadLetteredOn.Add(attempt);
            }
        }

        // Assert
        defersWritten.Should().Be(0);
        deadLetteredOn.Should().Equal(MaxAttempts);
    }

    [Fact]
    public async Task Execute_HandlerDefersExactlyTheMinimumRetryDistanceAhead_GivesTheAttemptBack()
    {
        // Arrange
        var until = _outcomeNow + BackgroundJobRetryPolicy.SoonestRetry;
        var repository = LandingRepository();
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(until));

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await repository.Received(1).TryDeferAsync(new AttemptRef(ProbeJob, 1), until.UtcDateTime, CancellationToken.None);
    }
}
