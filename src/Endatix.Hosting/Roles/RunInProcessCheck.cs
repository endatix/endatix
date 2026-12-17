using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Refuses to start a jobs host whose configuration does not end up running jobs and relaying: a source added after
/// <c>ConfigureEndatixJobs()</c> wins over the one the role adds, and would leave the host doing nothing.
/// </summary>
internal sealed class RunInProcessCheck(IConfiguration configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var overridden = JobsRole.RunInProcessKeys.FirstOrDefault(key => !bool.TryParse(configuration[key], out var on) || !on);
        if (overridden is not null)
        {
            throw new InvalidOperationException(
                $"{overridden} is set by a configuration source added after ConfigureEndatixJobs(). " +
                "Add every configuration source before calling it.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
