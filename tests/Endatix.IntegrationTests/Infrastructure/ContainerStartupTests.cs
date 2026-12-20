using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// A container that dies during startup is reported with why it stopped and is removed, so its name is free for the
/// next start (endatix#2153). A container under that name that this start did not create is never touched.
/// </summary>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class ContainerStartupTests
{
    private const string Image = "alpine:3.20";
    private const string DyingLog = "stand-in: the database exits during startup";
    private const int DyingExitCode = 3;

    [Fact]
    public async Task Container_that_exits_during_startup_is_reported_with_why_and_its_name_is_free_again()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var name = NewName();
        var startId = Guid.NewGuid().ToString("N");

        // Act
        var error = await Record.ExceptionAsync(() =>
            ContainerStartup.StartAsync(Dying(name, startId), new ContainerStart(name, startId), ct));
        await using var next = Healthy(name);
        await next.StartAsync(ct);

        // Assert
        error.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain(name)
            .And.Contain($"exit code {DyingExitCode}")
            .And.Contain(DyingLog);
        error!.InnerException.Should().NotBeNull();
        next.State.Should().Be(TestcontainersStates.Running);
    }

    [Fact]
    public async Task Failed_start_leaves_a_container_it_did_not_create_running()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var name = NewName();
        await using var foreign = Healthy(name);
        await foreign.StartAsync(ct);
        var startId = Guid.NewGuid().ToString("N");

        // Act: the name is taken, so this start fails with Docker's name Conflict.
        var error = await Record.ExceptionAsync(() =>
            ContainerStartup.StartAsync(Dying(name, startId), new ContainerStart(name, startId), ct));

        // Assert
        error.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("not the one this start created");
        error!.InnerException.Should().BeOfType<DockerApiException>()
            .Which.Message.Should().Contain("already in use");
        (await IsRunningAsync(name)).Should().BeTrue();
    }

    [Fact]
    public async Task Failed_start_of_a_reused_container_touches_nothing()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var name = NewName();

        // Act
        var error = await Record.ExceptionAsync(() =>
            ContainerStartup.StartAsync(Dying(name, startId: null), new ContainerStart(name, StartId: null), ct));

        // Assert
        error.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("not inspected");
        (await ExistsAsync(name)).Should().BeTrue();
        await RemoveAsync(name);
    }

    [Fact]
    public async Task Cancelled_start_stays_a_cancellation()
    {
        // Arrange
        var name = NewName();
        var startId = Guid.NewGuid().ToString("N");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        var error = await Record.ExceptionAsync(() =>
            ContainerStartup.StartAsync(Healthy(name, startId), new ContainerStart(name, startId), cancelled.Token));

        // Assert
        error.Should().BeAssignableTo<OperationCanceledException>();
    }

    private static string NewName() => $"endatix-startup-test-{Guid.NewGuid():N}";

    // Exits at once; the wait strategy then finds it stopped, as the SQL Server container was on CI.
    private static IContainer Dying(string name, string? startId) =>
        Labelled(new ContainerBuilder(Image), startId)
            .WithName(name)
            .WithEntrypoint("/bin/sh", "-c", $"echo '{DyingLog}'; exit {DyingExitCode}")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("true"))
            .Build();

    private static IContainer Healthy(string name, string? startId = null) =>
        Labelled(new ContainerBuilder(Image), startId)
            .WithName(name)
            .WithEntrypoint("/bin/sh", "-c", "trap 'exit 0' TERM; while :; do sleep 1; done")
            .Build();

    private static ContainerBuilder Labelled(ContainerBuilder builder, string? startId) =>
        startId is null ? builder : builder.WithLabel(ContainerStartup.StartIdLabel, startId);

    private static DockerClient Docker() =>
        TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();

    private static async Task<bool> IsRunningAsync(string name)
    {
        using var docker = Docker();
        var inspected = await docker.Containers.InspectContainerAsync(name, CancellationToken.None);
        return inspected.State?.Running == true;
    }

    private static async Task<bool> ExistsAsync(string name)
    {
        using var docker = Docker();
        try
        {
            await docker.Containers.InspectContainerAsync(name, CancellationToken.None);
            return true;
        }
        catch (DockerContainerNotFoundException)
        {
            return false;
        }
    }

    private static async Task RemoveAsync(string name)
    {
        using var docker = Docker();
        await docker.Containers.RemoveContainerAsync(
            name,
            new Docker.DotNet.Models.ContainerRemoveParameters { Force = true },
            CancellationToken.None);
    }
}
