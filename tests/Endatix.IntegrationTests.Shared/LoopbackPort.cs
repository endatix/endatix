using System.Net;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Endatix.IntegrationTests.Shared;

internal static class LoopbackPort
{
    internal static bool Required => Environment.GetEnvironmentVariable("ENDATIX_TEST_LOOPBACK_ONLY") == "1";

    internal static void Bind(CreateContainerParameters parameters, string port)
    {
        if (!Required)
        {
            return;
        }
        var ports = parameters.HostConfig?.PortBindings ?? throw new InvalidOperationException("Missing fixture port bindings.");
        ports[port] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
    }

    internal static async Task VerifyAsync(IContainer container, CancellationToken token)
    {
        if (!Required)
        {
            return;
        }
        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();
        var inspection = await docker.Containers.InspectContainerAsync(container.Id, token);
        var ports = inspection.NetworkSettings?.Ports ?? throw new InvalidOperationException("Missing fixture port bindings.");
        var bindings = ports.Values.Where(values => values is not null).SelectMany(values => values).ToList();
        if (bindings.Count == 0 || bindings.Any(port => !IPAddress.TryParse(port.HostIP, out var ip) || !IPAddress.IsLoopback(ip)))
        {
            throw new InvalidOperationException("The database fixture did not publish exclusively on loopback.");
        }
    }
}
