using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Refuses to start a role host whose configuration does not end up with the role's <c>RunInProcess</c> value: a source
/// added after the role's entry point, or a write to the configuration after it, wins over the role's own source.
/// </summary>
internal sealed class RunInProcessCheck(IConfiguration configuration, HostRole role) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var expected = RunInProcessSettings.ValueOf(role);
        var overridden = RunInProcessSettings.Keys.FirstOrDefault(key => !bool.TryParse(configuration[key], out var on) || on != expected);
        if (overridden is not null)
        {
            var entryPoint = RunInProcessSettings.EntryPointOf(role);
            throw new InvalidOperationException(
                $"{overridden} is set to '{configuration[overridden]}' after {entryPoint}, by a configuration " +
                $"source added later or a direct write to the configuration. {RunInProcessSettings.PurposeOf(role)}: " +
                $"remove the setting, or set it before {entryPoint} to have it ignored with a warning.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
