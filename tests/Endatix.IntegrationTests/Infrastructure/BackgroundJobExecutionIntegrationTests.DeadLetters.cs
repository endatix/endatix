using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Jobs.Runtime;

namespace Endatix.IntegrationTests;

/// <summary>
/// A job type's dead-letter handler, on a real scheduler store: called once a job of that type is dead-lettered,
/// on the node that wrote it, with the context of the job's last attempt.
/// </summary>
public sealed partial class BackgroundJobExecutionIntegrationTests
{
    [Fact]
    public async Task Dead_letter_handler_is_called_once_when_the_last_attempt_fails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var deadLetters = new ProbeDeadLetters();
        await using var node = await JobsTestNode.Create(
            database, FastAttempts(2), services => services.AddProbe(new ProbeInvocations(), deadLetters))
            .StartedAsync(ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.Throw), ct);
        await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.DeadLettered, RetryPatience), ct);
        var called = await JobsTestWait.UntilAsync(
            () => Task.FromResult(deadLetters.For(jobId).Count > 0), TimeSpan.FromSeconds(10), ct);
        var calledAgain = await JobsTestWait.UntilAsync(
            () => Task.FromResult(deadLetters.For(jobId).Count > 1), TimeSpan.FromSeconds(3), ct);

        // Assert — once, with the context of the last attempt.
        called.Should().BeTrue();
        calledAgain.Should().BeFalse();
        var job = deadLetters.For(jobId).Should().ContainSingle().Subject;
        job.JobType.Should().Be(ProbePayload.JobType);
        job.TenantId.Should().Be(TenantId);
        job.AttemptCount.Should().Be(2);
    }

    [Fact]
    public async Task Dead_letter_handler_is_called_when_the_node_running_the_last_attempt_is_lost()
    {
        // Arrange — one attempt, run on node A, which dies while running it; node B recovers the firing.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var onA = new ProbeInvocations();
        var deadLettersOnB = new ProbeDeadLetters();
        await using var nodeA = await StartNodeAsync(new(database, onA, OneAttemptOn("node-a")), ct);
        var jobId = await nodeA.EnqueueAsync(Probe(ProbeBehaviours.Block), ct);
        (await JobsTestWait.UntilAsync(() => Task.FromResult(onA.CountFor(jobId) == 1), Patience, ct))
            .Should().BeTrue("node A must be running the last attempt when it dies");
        await using var nodeB = await JobsTestNode.Create(
            database, OneAttemptOn("node-b"), services => services.AddProbe(new ProbeInvocations(), deadLettersOnB))
            .StartedAsync(ct);

        // Act
        await nodeA.KillAsync();
        var row = await database.WaitForStatusAsync(jobId, JobStatus.DeadLettered, ct);
        var called = await JobsTestWait.UntilAsync(
            () => Task.FromResult(deadLettersOnB.For(jobId).Count > 0), TimeSpan.FromSeconds(10), ct);

        // Assert
        row.ErrorMessage.Should().Be(BackgroundJobMessages.StoppedOnLastAttempt);
        called.Should().BeTrue();
        deadLettersOnB.For(jobId).Should().ContainSingle().Which.AttemptCount.Should().Be(1);
    }

    private static Dictionary<string, string?> OneAttemptOn(string instanceId) =>
        new(InstanceId(instanceId)) { [ProbeKey("MaxAttempts")] = "1" };
}
