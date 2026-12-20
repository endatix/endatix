using DotNet.Testcontainers.Containers;

namespace Endatix.IntegrationTests.Shared;

/// <summary>Starts a session container.</summary>
internal static class ContainerStartup
{
    public static Task StartAsync(IContainer container, string name, CancellationToken cancellationToken) =>
        container.StartAsync(cancellationToken);
}
