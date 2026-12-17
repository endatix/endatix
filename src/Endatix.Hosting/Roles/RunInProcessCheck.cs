using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Refuses to start a role host whose configuration does not end up with the role's <c>RunInProcess</c> value: a source
/// added after the role's entry point wins over the one the role adds, and would leave a jobs host doing nothing or an
/// API host running jobs.
/// </summary>
internal sealed class RunInProcessCheck(IConfiguration configuration, HostRole role) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var expected = RunInProcessSettings.ValueOf(role);
        var overridden = RunInProcessSettings.Keys.FirstOrDefault(key => !bool.TryParse(configuration[key], out var on) || on != expected);
        if (overridden is not null)
        {
            throw new InvalidOperationException(
                $"{overridden} is set by a configuration source added after {EntryPointOf(role)}. " +
                "Add every configuration source before calling it.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static string EntryPointOf(HostRole role) => role switch
    {
        HostRole.Jobs => "ConfigureEndatixJobs()",
        HostRole.Api => "ConfigureEndatixApi()",
        _ => throw new InvalidOperationException($"Unknown host role {role}."),
    };
}
