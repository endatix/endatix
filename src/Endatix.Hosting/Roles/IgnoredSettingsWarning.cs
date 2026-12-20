using Endatix.Framework.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Warns once per ignored setting, when the host starts: an operator who set one, for example to keep jobs off a jobs
/// host or on an API host, would otherwise not learn that the host does not follow it.
/// </summary>
internal sealed partial class IgnoredSettingsWarning(
    IConfiguration configuration,
    HostRole role,
    ILogger<IgnoredSettingsWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Action<ILogger, string> log = role switch
        {
            HostRole.Jobs => LogIgnoredOnJobsHost,
            HostRole.Api => LogIgnoredOnApiHost,
            _ => throw new InvalidOperationException($"Unknown host role {role}."),
        };
        foreach (var key in RunInProcessSettings.IgnoredKeys(configuration, role))
        {
            log(logger, key);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.JOBS_HOST_SETTING_IGNORED,
        Level = LogLevel.Warning,
        Message = "{SettingKey} is ignored on a jobs host, which always runs jobs and relays the outbox into them. Remove the setting from this host's configuration.")]
    private static partial void LogIgnoredOnJobsHost(ILogger logger, string settingKey);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.API_HOST_SETTING_IGNORED,
        Level = LogLevel.Warning,
        Message = "{SettingKey} is ignored on an API host, which never runs jobs or relays the outbox: a jobs host does both. Remove the setting from this host's configuration.")]
    private static partial void LogIgnoredOnApiHost(ILogger logger, string settingKey);
}
