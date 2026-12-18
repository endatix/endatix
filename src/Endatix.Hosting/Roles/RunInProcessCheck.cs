using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Refuses to start a jobs host whose configuration does not end up running jobs and relaying: a source added after
/// <c>ConfigureEndatixJobs()</c>, or a write to the configuration after it, wins over the role's own source.
/// </summary>
internal sealed class RunInProcessCheck(IConfiguration configuration) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var overridden = JobsRole.RunInProcessKeys.FirstOrDefault(key => !bool.TryParse(configuration[key], out var on) || !on);
        if (overridden is not null)
        {
            throw new InvalidOperationException(
                $"{overridden} is set to '{configuration[overridden]}' after ConfigureEndatixJobs(), by a configuration " +
                "source added later or a direct write to the configuration. A jobs host always runs jobs and relays the " +
                "outbox: remove the setting, or set it before ConfigureEndatixJobs() to have it ignored with a warning.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
