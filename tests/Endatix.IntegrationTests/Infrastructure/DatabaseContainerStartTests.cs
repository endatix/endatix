using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// Every fixture of a test process shares one start of the database container: a failure is rethrown to all of them
/// instead of a second container starting under the same name (endatix#2153). No Docker: the start is a fake.
/// </summary>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class DatabaseContainerStartTests
{
    private const int Fixtures = 8;

    private static readonly IntegrationDatabaseSettings _settings =
        new(TestDatabaseProvider.SqlServer, new EndatixTestcontainersSettings(ReuseContainers: false));

    [Fact]
    public async Task Concurrent_fixtures_share_one_failed_start_and_get_its_error()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fake = new CountingStart();
        var database = new DatabaseContainerStart(fake.StartAsync);
        var failure = new InvalidOperationException("Container endatix-tests-1-sqlserver did not start: exited");

        // Act
        var fixtures = Enumerable.Range(0, Fixtures)
            .Select(_ => Record.ExceptionAsync(() => database.ServerAsync(_settings, ct)).AsTask())
            .ToList();
        fake.Fail(failure);
        var errors = await Task.WhenAll(fixtures);
        var later = await Record.ExceptionAsync(() => database.ServerAsync(_settings, ct));

        // Assert
        fake.Calls.Should().Be(1);
        errors.Should().AllSatisfy(error => error.Should().BeSameAs(failure));
        later.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task Concurrent_fixtures_share_one_successful_start()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fake = new CountingStart();
        var database = new DatabaseContainerStart(fake.StartAsync);
        var server = new TestDatabaseServer(TestDatabaseProvider.SqlServer, "Server=sqlserver;");

        // Act
        var fixtures = Enumerable.Range(0, Fixtures).Select(_ => database.ServerAsync(_settings, ct)).ToList();
        fake.Succeed(server);
        var servers = await Task.WhenAll(fixtures);

        // Assert
        fake.Calls.Should().Be(1);
        servers.Should().AllSatisfy(started => started.Should().BeSameAs(server));
    }

    [Fact]
    public async Task Fixture_with_other_settings_gets_the_failed_start_not_a_settings_conflict()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fake = new CountingStart();
        var database = new DatabaseContainerStart(fake.StartAsync);
        var failure = new InvalidOperationException("did not start");
        var first = Record.ExceptionAsync(() => database.ServerAsync(_settings, ct)).AsTask();
        fake.Fail(failure);
        await first;

        // Act
        var other = await Record.ExceptionAsync(() =>
            database.ServerAsync(_settings with { Provider = TestDatabaseProvider.PostgreSql }, ct));

        // Assert
        other.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task Fixture_with_other_settings_after_a_successful_start_gets_a_settings_conflict()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fake = new CountingStart();
        var database = new DatabaseContainerStart(fake.StartAsync);
        var first = database.ServerAsync(_settings, ct);
        fake.Succeed(new TestDatabaseServer(TestDatabaseProvider.SqlServer, "Server=sqlserver;"));
        await first;

        // Act
        var other = await Record.ExceptionAsync(() =>
            database.ServerAsync(_settings with { Provider = TestDatabaseProvider.PostgreSql }, ct));

        // Assert
        other.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("already started SqlServer");
        fake.Calls.Should().Be(1);
    }

    // A start that counts its calls and finishes when the test says, so every fixture is waiting before it ends.
    private sealed class CountingStart
    {
        private readonly TaskCompletionSource<TestDatabaseServer> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<TestDatabaseServer> StartAsync(IntegrationDatabaseSettings settings)
        {
            Interlocked.Increment(ref _calls);
            return _result.Task;
        }

        public void Fail(Exception error) => _result.SetException(error);

        public void Succeed(TestDatabaseServer server) => _result.SetResult(server);
    }
}
