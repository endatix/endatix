using System.Diagnostics.Metrics;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public sealed class MeterJobMetricsTests : IDisposable
{
    private readonly ServiceProvider _services;
    private readonly IMeterFactory _meterFactory;
    private readonly MeterListener _listener = new();
    private readonly List<Instrument> _published = [];
    private readonly List<RecordedMeasurement> _measurements = [];

    public MeterJobMetricsTests()
    {
        _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        _meterFactory = _services.GetRequiredService<IMeterFactory>();

        // Meters are process-wide, so listening only to this test's factory keeps other tests' meters out.
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Scope == _meterFactory)
            {
                _published.Add(instrument);
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(OnMeasurement);
        _listener.SetMeasurementEventCallback<int>(OnMeasurement);
        _listener.SetMeasurementEventCallback<double>(OnMeasurement);
        _listener.Start();
    }

    public static TheoryData<JobLifecycleEvent, string> EventTagValues => new()
    {
        { JobLifecycleEvent.Enqueued, "enqueued" },
        { JobLifecycleEvent.Claimed, "claimed" },
        { JobLifecycleEvent.Completed, "completed" },
        { JobLifecycleEvent.Failed, "failed" },
        { JobLifecycleEvent.RetryScheduled, "retry_scheduled" },
        { JobLifecycleEvent.DeadLettered, "dead_lettered" },
        { JobLifecycleEvent.Canceled, "canceled" },
        { JobLifecycleEvent.Abandoned, "abandoned" },
        { JobLifecycleEvent.Deferred, "deferred" },
    };

    public static TheoryData<JobAttemptOutcome, string> OutcomeTagValues => new()
    {
        { JobAttemptOutcome.Completed, "completed" },
        { JobAttemptOutcome.Failed, "failed" },
        { JobAttemptOutcome.RetryScheduled, "retry_scheduled" },
        { JobAttemptOutcome.DeadLettered, "dead_lettered" },
        { JobAttemptOutcome.Canceled, "canceled" },
        { JobAttemptOutcome.Abandoned, "abandoned" },
        { JobAttemptOutcome.Deferred, "deferred" },
    };

    [Fact]
    public void Constructor_MeterFactory_PublishesInstrumentsOnJobsMeter()
    {
        // Arrange / Act
        CreateMetrics();

        // Assert
        _published.Select(instrument => $"{instrument.Meter.Name}/{instrument.Name}").Should().BeEquivalentTo(
            "Endatix.Jobs/endatix.jobs.events",
            "Endatix.Jobs/endatix.jobs.duration");
    }

    [Fact]
    public void Record_LifecycleEvent_CountsOneEventTaggedWithTypeAndEvent()
    {
        // Arrange
        var metrics = CreateMetrics();

        // Act
        metrics.Record(JobLifecycleEvent.RetryScheduled, "Test.Echo");

        // Assert
        var measurement = _measurements.Should().ContainSingle().Subject;
        measurement.Instrument.Should().BeOfType<Counter<long>>()
            .Which.Name.Should().Be("endatix.jobs.events");
        measurement.Instrument.Unit.Should().Be("{event}");
        measurement.Value.Should().Be(1L);
        measurement.Tags.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["endatix.job.type"] = "Test.Echo",
            ["endatix.job.event"] = "retry_scheduled",
        });
    }

    [Theory]
    [MemberData(nameof(EventTagValues))]
    public void Record_EachLifecycleEvent_TagsSnakeCaseName(JobLifecycleEvent lifecycleEvent, string expected)
    {
        // Arrange
        var metrics = CreateMetrics();

        // Act
        metrics.Record(lifecycleEvent, "Test.Echo");

        // Assert
        _measurements.Should().ContainSingle().Which.Tags["endatix.job.event"].Should().Be(expected);
    }

    [Fact]
    public void ObserveDuration_Attempt_RecordsSecondsTaggedWithTypeAndOutcome()
    {
        // Arrange
        var metrics = CreateMetrics();

        // Act
        metrics.ObserveDuration("Test.Echo", TimeSpan.FromMilliseconds(1500), JobAttemptOutcome.Completed);

        // Assert
        var measurement = _measurements.Should().ContainSingle().Subject;
        var histogram = measurement.Instrument.Should().BeOfType<Histogram<double>>().Subject;
        histogram.Name.Should().Be("endatix.jobs.duration");
        histogram.Unit.Should().Be("s");
        histogram.Advice.Should().NotBeNull("the SDK's default boundaries assume milliseconds");
        histogram.Advice!.HistogramBucketBoundaries.Should().NotBeNullOrEmpty();
        measurement.Value.Should().Be(1.5d);
        measurement.Tags.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["endatix.job.type"] = "Test.Echo",
            ["endatix.job.outcome"] = "completed",
        });
    }

    [Theory]
    [MemberData(nameof(OutcomeTagValues))]
    public void ObserveDuration_EachOutcome_TagsSnakeCaseName(JobAttemptOutcome outcome, string expected)
    {
        // Arrange
        var metrics = CreateMetrics();

        // Act
        metrics.ObserveDuration("Test.Echo", TimeSpan.FromSeconds(1), outcome);

        // Assert
        _measurements.Should().ContainSingle().Which.Tags["endatix.job.outcome"].Should().Be(expected);
    }

    [Fact]
    public void EveryMethod_ValueThisVersionDoesNotName_TagsOther()
    {
        // Arrange
        var metrics = CreateMetrics();

        // Act
        metrics.Record((JobLifecycleEvent)999, "Test.Echo");
        metrics.ObserveDuration("Test.Echo", TimeSpan.FromSeconds(1), (JobAttemptOutcome)999);

        // Assert
        _measurements.Select(measurement => measurement.Tags.GetValueOrDefault("endatix.job.event")
                ?? measurement.Tags["endatix.job.outcome"])
            .Should().Equal("_OTHER", "_OTHER");
    }

    [Fact]
    public void EveryMethod_Called_TagsNoTenant()
    {
        // Arrange
        var metrics = CreateMetrics();

        // Act
        metrics.Record(JobLifecycleEvent.Completed, "Test.Echo");
        metrics.ObserveDuration("Test.Echo", TimeSpan.FromSeconds(1), JobAttemptOutcome.Completed);

        // Assert — a tenant id per series would grow without bound.
        _measurements.Should().HaveCount(2);
        _measurements.SelectMany(measurement => measurement.Tags.Keys)
            .Should().NotContain(key => key.Contains("tenant", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void JobsAssembly_ReferencedAssemblies_ExcludeOpenTelemetry()
    {
        // Arrange
        var jobsAssembly = typeof(MeterJobMetrics).Assembly;

        // Act
        var referenced = jobsAssembly.GetReferencedAssemblies().Select(name => name.Name);

        // Assert — the host's pipeline exports the meter, so the module needs only the base library.
        referenced.Should().NotContain(name => name!.StartsWith("OpenTelemetry", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        _listener.Dispose();
        _services.Dispose();
    }

    private MeterJobMetrics CreateMetrics() => new(_meterFactory);

    private void OnMeasurement<T>(
        Instrument instrument,
        T value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags,
        object? state) where T : struct =>
        _measurements.Add(new RecordedMeasurement(
            instrument,
            value,
            tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value)));

    private sealed record RecordedMeasurement(
        Instrument Instrument,
        object Value,
        IReadOnlyDictionary<string, object?> Tags);
}
