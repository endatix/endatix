using Endatix.Framework.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Roles;

/// <summary>The role hosts that decide for themselves whether they run jobs and relay the outbox.</summary>
internal enum HostRole
{
    Jobs,
    Api,
}

/// <summary>The settings a host found in its configuration and does not follow.</summary>
internal sealed record IgnoredSettings(IReadOnlyList<string> Keys, HostRole Role);

/// <summary>
/// Warns once per ignored setting, when the host starts: an operator who set one, for example to keep jobs off this
/// host, would otherwise not learn that the host does not follow it.
/// </summary>
internal sealed partial class IgnoredSettingsWarning(IgnoredSettings settings, ILogger<IgnoredSettingsWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Action<ILogger, string> log = settings.Role switch
        {
            HostRole.Jobs => LogIgnoredOnJobsHost,
            HostRole.Api => LogIgnoredOnApiHost,
            _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Role, "Unknown host role."),
        };
        foreach (var key in settings.Keys)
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
