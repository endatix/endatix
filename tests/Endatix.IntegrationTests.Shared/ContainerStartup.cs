using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Endatix.IntegrationTests.Shared;

/// <summary>
/// Starts a session container. When the start fails, the container this start created is removed, and the error says
/// why it stopped: its state, exit code, whether it was OOM-killed, and the end of its log. Without this, a container
/// that exits during startup fails with Docker's "is not running" (the wait strategy's exec finds it stopped), and it
/// keeps its name, so the next start under that name fails with a name Conflict.
/// </summary>
/// <remarks>
/// A start proves a container is its own by a label holding a value of its own (<see cref="StartIdLabel"/>), because
/// Testcontainers no longer gives the container's id after a failed start. A container under the same name without that
/// value (another process's, or a reused one) is never touched. A reused container gets no such label, since a label
/// would change the reuse hash, so a failed start of one is reported with the start's own error only.
/// </remarks>
internal static class ContainerStartup
{
    public const string StartIdLabel = "org.endatix.tests.start-id";

    private const string LogTail = "40";

    public static async Task StartAsync(IContainer container, ContainerStart start, CancellationToken cancellationToken)
    {
        var (name, startId) = start;
        try
        {
            await container.StartAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            var why = startId is null
                ? "not inspected, as a reused container may be another run's"
                : await DescribeAndRemoveOwnAsync(name, startId);

            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new InvalidOperationException($"Container {name} did not start: {why}", ex);
        }
    }

    // Best effort for any failure: the start's own error, the inner one, is what the caller has to see.
    private static async Task<string> DescribeAndRemoveOwnAsync(string name, string startId)
    {
        try
        {
            using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig
                .GetDockerClientBuilder(Guid.Empty)
                .Build();
            var inspected = await docker.Containers.InspectContainerAsync(name, CancellationToken.None);
            if (inspected.Config?.Labels is null
                || !inspected.Config.Labels.TryGetValue(StartIdLabel, out var labelled)
                || labelled != startId)
            {
                return $"left as it is: the container named {name} is not the one this start created";
            }

            var why = await DescribeAsync(docker, inspected);
            return why + await RemoveAsync(docker, inspected.ID);
        }
        catch (DockerContainerNotFoundException)
        {
            return "it was never created, or is gone";
        }
        catch (Exception ex)
        {
            return $"could not inspect it: {ex.Message}";
        }
    }

    private static async Task<string> DescribeAsync(IDockerClient docker, ContainerInspectResponse inspected)
    {
        var state = inspected.State;
        var described = $"{state?.Status}, exit code {state?.ExitCode}, OOM-killed {state?.OOMKilled}.";
        try
        {
            using var logs = await docker.Containers.GetContainerLogsAsync(
                inspected.ID,
                new ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Tail = LogTail },
                CancellationToken.None);
            var (stdout, stderr) = await logs.ReadOutputToEndAsync(CancellationToken.None);
            return $"{described} Last {LogTail} log lines:\n{stdout}{stderr}";
        }
        catch (Exception ex)
        {
            return $"{described} Could not read its log: {ex.Message}";
        }
    }

    private static async Task<string> RemoveAsync(IDockerClient docker, string id)
    {
        try
        {
            await docker.Containers.RemoveContainerAsync(
                id,
                new ContainerRemoveParameters { Force = true },
                CancellationToken.None);
            return string.Empty;
        }
        catch (DockerContainerNotFoundException)
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            return $"\nCould not remove it, so its name may still be taken: {ex.Message}";
        }
    }
}

/// <summary>
/// The name a start gives its container, and the value of <see cref="ContainerStartup.StartIdLabel"/> that proves the
/// container is this start's; <c>null</c> for a reused container, which gets no label.
/// </summary>
internal sealed record ContainerStart(string Name, string? StartId)
{
    public static ContainerStart For(string name, EndatixTestcontainersSettings settings) =>
        new(name, settings.ReuseContainers ? null : Guid.NewGuid().ToString("N"));
}
