using Endatix.Core.Abstractions;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

public sealed class RebuildSweepTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();
    private readonly IRebuildRunner _runner = Substitute.For<IRebuildRunner>();
    private readonly DateTime _now = DateTime.UtcNow;

    public RebuildSweepTests()
    {
        _clock.Now.Returns(new DateTimeOffset(_now));
    }

    [Fact]
    public async Task StopStalledAsync_StopsARunningRebuildWithNoPagePastTheStallLimit()
    {
        // Arrange
        var stalled = await _store.AddAsync(Running(_now - RebuildSweep.StallLimit - TimeSpan.FromMinutes(1)), Ct);
        var moving = await _store.AddAsync(Running(_now - TimeSpan.FromMinutes(1), RebuildTestDb.FORM_ID + 1), Ct);
        await _store.AddAsync(RebuildTestDb.Completed(at: _now - TimeSpan.FromDays(1), formId: RebuildTestDb.FORM_ID + 2), Ct);
        _runner.Queues.Returns(true);
        await using var db = _store.Open();

        // Act
        var stopped = await new RebuildSweep(db, _clock, _runner).StopStalledAsync(Ct);

        // Assert
        stopped.Should().Be(1);
        (await _store.ReadAsync(stalled.Id, Ct)).Resumable.Should().BeTrue();
        (await _store.ReadAsync(moving.Id, Ct)).Status.Should().Be(ReportingRebuildStatus.Running);
    }

    [Theory]
    [InlineData(true, ReportingRebuildStatus.Queued)]
    [InlineData(false, ReportingRebuildStatus.Failed)]
    public async Task StopStalledAsync_GivesAQueuedRebuildTheQueuedLimitOnlyWhereRunsWaitInAQueue(
        bool queues,
        string status)
    {
        // Arrange
        var queued = RebuildTestDb.Stopped(at: _now - TimeSpan.FromHours(1));
        queued.Resume(_now - TimeSpan.FromHours(1));
        await _store.AddAsync(queued, Ct);
        _runner.Queues.Returns(queues);
        await using var db = _store.Open();

        // Act
        await new RebuildSweep(db, _clock, _runner).StopStalledAsync(Ct);

        // Assert
        (await _store.ReadAsync(queued.Id, Ct)).Status.Should().Be(status);
    }

    private static ReportingRebuild Running(DateTime progressAt, long formId = RebuildTestDb.FORM_ID)
    {
        var rebuild = RebuildTestDb.New(formId: formId);
        rebuild.BeginRunning(progressAt);
        return rebuild;
    }
}
