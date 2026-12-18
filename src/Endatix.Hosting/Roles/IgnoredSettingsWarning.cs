using Endatix.Framework.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Warns once per ignored setting, when the host starts: an operator who set one, for example to keep jobs off this
/// host, would otherwise not learn that the host does not follow it.
/// </summary>
internal sealed partial class IgnoredSettingsWarning(IConfiguration configuration, ILogger<IgnoredSettingsWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var key in JobsRole.IgnoredKeys(configuration))
        {
            LogSettingIgnored(logger, key);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.JOBS_HOST_SETTING_IGNORED,
        Level = LogLevel.Warning,
        Message = "{SettingKey} is ignored on a jobs host, which always runs jobs and relays the outbox into them. Remove the setting from this host's configuration.")]
    private static partial void LogSettingIgnored(ILogger logger, string settingKey);
}
