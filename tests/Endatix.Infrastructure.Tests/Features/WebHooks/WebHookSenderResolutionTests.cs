using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Tests.Features.ReCaptcha;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class WebHookSenderResolutionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TryBindAsync_DatabaseUnreachable_KeepsSenderUnknownAndAdmissionsClosed()
    {
        // Arrange
        var selection = new WebHookDeliverySelection();
        var logger = new RecordingLogger<WebHookAuthorityStartup>();

        // Act
        var bound = await new WebHookSenderResolution(_ => throw new UnreachableDatabase(), selection, logger).TryBindAsync(Ct);

        // Assert
        bound.Should().BeFalse();
        selection.Sender.Should().Be(WebHookSender.Unknown);
        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task TryBindAsync_UnexpectedError_IsNotTreatedAsUnreachable()
    {
        // Arrange
        var selection = new WebHookDeliverySelection();

        // Act
        var resolution = new WebHookSenderResolution(_ => throw new FormatException(), selection,
            new RecordingLogger<WebHookAuthorityStartup>());
        var bind = () => resolution.TryBindAsync(Ct);

        // Assert
        await bind.Should().ThrowAsync<FormatException>();
        selection.Sender.Should().Be(WebHookSender.Unknown);
    }

    [Fact]
    public async Task TryBindAsync_StoreAnswersWithAnError_FailsInsteadOfWaiting()
    {
        // Arrange — permission denied: the store is reachable, so waiting cannot help.
        var selection = new WebHookDeliverySelection();
        var resolution = new WebHookSenderResolution(_ => throw new NpgsqlException("permission denied for schema integrations"),
            selection, new RecordingLogger<WebHookAuthorityStartup>());

        // Act
        var bind = () => resolution.TryBindAsync(Ct);

        // Assert
        await bind.Should().ThrowAsync<NpgsqlException>();
        selection.Sender.Should().Be(WebHookSender.Unknown);
    }

    [Fact]
    public void EnsureGated_RelayGateRegisteredByType_IsWrappedBySenderSelection()
    {
        // Arrange
        var services = new ServiceCollection().AddScoped<IOutboxRelayGate, PlainGate>();
        WebHookSubscriberRegistration.Register(services, new BackgroundJobTypeDefaults());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var ensure = () => WebHookAdmissionGate.EnsureGated(scope.ServiceProvider);

        // Assert
        ensure.Should().NotThrow();
        scope.ServiceProvider.GetRequiredService<IOutboxRelayGate>().Should().BeOfType<WebHookAdmissionGate>();
    }

    [Fact]
    public void EnsureGated_AnotherDecoratorWrapsTheWebHookGate_AcceptsTheHost()
    {
        // Arrange — a host (or test host) may decorate the relay gate after webhook setup has wrapped it.
        var services = new ServiceCollection().AddScoped<IOutboxRelayGate, PlainGate>();
        WebHookSubscriberRegistration.Register(services, new BackgroundJobTypeDefaults());
        var own = services.Last(d => d.ServiceType == typeof(IOutboxRelayGate));
        services.AddScoped<IOutboxRelayGate>(sp => new OuterGate((IOutboxRelayGate)own.ImplementationFactory!(sp)));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var ensure = () => WebHookAdmissionGate.EnsureGated(scope.ServiceProvider);

        // Assert
        ensure.Should().NotThrow();
    }

    [Fact]
    public void EnsureGated_RelayRegisteredAfterWebHooks_RefusesTheHost()
    {
        // Arrange
        var services = new ServiceCollection();
        WebHookSubscriberRegistration.Register(services, new BackgroundJobTypeDefaults());
        services.AddScoped<IOutboxRelayGate, PlainGate>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Act
        var ensure = () => WebHookAdmissionGate.EnsureGated(scope.ServiceProvider);

        // Assert
        ensure.Should().Throw<InvalidOperationException>().WithMessage("*not gated*");
    }

    [Fact]
    public async Task BindWhenReadableAsync_DatabaseReturns_BindsOnceWithTheSenderItReads()
    {
        // Arrange
        var selection = new WebHookDeliverySelection();
        var reads = 0;
        Task<WebHookSender> Read(CancellationToken _) =>
            ++reads < 3 ? throw new UnreachableDatabase() : Task.FromResult(WebHookSender.Rows);

        // Act
        await new WebHookSenderResolution(Read, selection, new RecordingLogger<WebHookAuthorityStartup>())
            .BindWhenReadableAsync(TimeSpan.FromMilliseconds(1), Ct);

        // Assert
        reads.Should().Be(3);
        selection.Sender.Should().Be(WebHookSender.Rows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_SenderNotSelectedOrPaused_DefersWithoutSpendingTheAttempt(bool paused)
    {
        // Arrange
        var selection = new WebHookDeliverySelection();
        if (paused)
        { selection.Bind(WebHookSender.Paused); }
        using var services = new ServiceCollection().BuildServiceProvider();
        var handler = new SelectedWebHookJob(services, selection);
        var job = new BackgroundJobContext(1, handler.JobType, 1, "{}", 1);

        // Act
        var outcome = await handler.ExecuteAsync(job, Ct);

        // Assert
        outcome.Should().BeOfType<JobOutcome.Defer>().Which.Until.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    private sealed class UnreachableDatabase() : NpgsqlException("Failed to connect", new IOException("Connection refused"));

    private sealed class OuterGate(IOutboxRelayGate inner) : IOutboxRelayGate
    {
        public Task<bool> IsRelayEnabledAsync(CancellationToken cancellationToken) => inner.IsRelayEnabledAsync(cancellationToken);
    }

    private sealed class PlainGate : IOutboxRelayGate
    {
        public Task<bool> IsRelayEnabledAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
