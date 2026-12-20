using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Endatix.IntegrationTests.Shared;

/// <summary>
/// Starts a session container. One that fails to start is removed, and the error says why it stopped: its state, exit
/// code, whether it was OOM-killed, and the end of its log. Without this, a container that exits during startup fails
/// with Docker's "is not running" (the wait strategy's exec finds it stopped), and it keeps its name, so the next start
/// under that name fails with a name Conflict.
/// </summary>
internal static class ContainerStartup
{
    private const string LogTail = "40";

    // After a failed start Testcontainers no longer gives the container's id, so it is found by its name.
    public static async Task StartAsync(IContainer container, string name, CancellationToken cancellationToken)
    {
        try
        {
            await container.StartAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();
            var why = await DescribeAsync(docker, name);
            await RemoveAsync(docker, name);
            throw new InvalidOperationException($"Container {name} did not start: {why}", ex);
        }
    }

    // Best effort: a container that cannot be inspected still fails with the start's own error, as the inner one.
    private static async Task<string> DescribeAsync(IDockerClient docker, string name)
    {
        try
        {
            var state = (await docker.Containers.InspectContainerAsync(name, CancellationToken.None)).State;
            using var logs = await docker.Containers.GetContainerLogsAsync(
                name,
                new ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Tail = LogTail },
                CancellationToken.None);
            var (stdout, stderr) = await logs.ReadOutputToEndAsync(CancellationToken.None);
            return $"{state?.Status}, exit code {state?.ExitCode}, OOM-killed {state?.OOMKilled}. " +
                   $"Last {LogTail} log lines:\n{stdout}{stderr}";
        }
        catch (DockerApiException ex)
        {
            return $"could not inspect it: {ex.Message}";
        }
    }

    private static async Task RemoveAsync(IDockerClient docker, string name)
    {
        try
        {
            await docker.Containers.RemoveContainerAsync(
                name,
                new ContainerRemoveParameters { Force = true },
                CancellationToken.None);
        }
        catch (DockerContainerNotFoundException)
        {
            // Never created, or already gone: the name is free either way.
        }
    }
}
