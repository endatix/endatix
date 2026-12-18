using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.IntegrationTests.Infrastructure.OutboxContract;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>The outbox contract's own parts, checked without a host.</summary>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P2")]
[Trait("Lane", "Jobs")]
public sealed class OutboxContractHarnessTests
{
    [Fact]
    public void Change_text_shows_a_duplicate_row_the_table_gained()
    {
        // Arrange
        IReadOnlyList<string> before = ["X"];
        IReadOnlyList<string> after = ["X", "X"];

        // Act
        var text = DatabaseFingerprint.ChangeText("jobs enqueued", before, after);

        // Assert
        text.Should().Be("jobs enqueued ( +X)");
    }

    [Theory]
    [InlineData("\"public\".\"t\" +1583093199960801280|a", "\"public\".\"t\" +id|a")]
    [InlineData("{\"outboxMessageId\":9300000010}", "{\"outboxMessageId\":id}")]
    [InlineData("\"public\".\"t\" +ref12345678901|a", "\"public\".\"t\" +ref12345678901|a")]
    [InlineData("\"public\".\"t\" +jti_1583093199960801280|a", "\"public\".\"t\" +jti_id|a")]
    [InlineData("\"public\".\"t\" +1583093199960801280x|a", "\"public\".\"t\" +idx|a")]
    public void Masked_replaces_a_long_number_unless_a_letter_or_digit_comes_before_it(string change, string expected)
    {
        // Act
        var masked = RunDelta.Masked(change);

        // Assert
        masked.Should().Be(expected);
    }

    [Fact]
    public async Task Probed_handler_disposes_a_handler_its_factory_built()
    {
        // Arrange
        var built = new DisposableHandler();

        // Act
        await using var provider = await ResolveWrappedHandlerInOneScopeAsync(
            services => services.AddKeyedScoped<IBackgroundJobHandler>(DisposableHandler.JOB_TYPE, (_, _) => built));

        // Assert
        built.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Probed_handler_disposes_the_shared_handler_a_forwarding_factory_returns()
    {
        // Arrange
        static void RegisterForwardingFactory(IServiceCollection services)
        {
            services.AddSingleton<DisposableHandler>();
            services.AddKeyedScoped<IBackgroundJobHandler>(
                DisposableHandler.JOB_TYPE, (provider, _) => provider.GetRequiredService<DisposableHandler>());
        }

        // Act
        await using var provider = await ResolveWrappedHandlerInOneScopeAsync(RegisterForwardingFactory);

        // Assert
        provider.GetRequiredService<DisposableHandler>().Disposed.Should().BeTrue(
            "the wrapper disposes what a factory returns, so a factory registration must build a fresh handler");
    }

    [Fact]
    public async Task Probed_handler_leaves_a_registered_instance_to_its_owner()
    {
        // Arrange
        var instance = new DisposableHandler();
        var services = new ServiceCollection();
        services.AddSingleton(new JobRunProbe());
        services.AddKeyedSingleton<IBackgroundJobHandler>(DisposableHandler.JOB_TYPE, instance);
        ProbedJobHandler.Wrap(services);

        // Act
        await using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredKeyedService<IBackgroundJobHandler>(DisposableHandler.JOB_TYPE);
        }

        // Assert
        instance.Disposed.Should().BeFalse();
    }

    private static async Task<ServiceProvider> ResolveWrappedHandlerInOneScopeAsync(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new JobRunProbe());
        register(services);
        ProbedJobHandler.Wrap(services);
        var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>(DisposableHandler.JOB_TYPE);
        }

        return provider;
    }

    private sealed class DisposableHandler : IBackgroundJobHandler, IDisposable
    {
        public const string JOB_TYPE = "ContractDisposable";

        public string JobType => JOB_TYPE;

        public bool Disposed { get; private set; }

        public Task<Result> ExecuteAsync(BackgroundJobContext job, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success());

        public void Dispose() => Disposed = true;
    }
}
