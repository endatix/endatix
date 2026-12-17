using Endatix.Framework.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Warns once, when a jobs host starts, that it ignores <see cref="JobsRole.RUN_IN_PROCESS_KEY"/>: an operator who
/// set it to keep jobs off this host would otherwise not learn that the host runs them anyway.
/// </summary>
internal sealed partial class RunInProcessIgnoredWarning(ILogger<RunInProcessIgnoredWarning> logger) : IHostedService
{
    /// <summary>Whether <paramref name="configuration"/> sets the key to anything but true.</summary>
    public static bool AppliesTo(IConfiguration configuration) =>
        configuration[JobsRole.RUN_IN_PROCESS_KEY] is { } value && !(bool.TryParse(value, out var on) && on);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        LogSettingIgnored(logger, JobsRole.RUN_IN_PROCESS_KEY);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.JOBS_HOST_SETTING_IGNORED,
        Level = LogLevel.Warning,
        Message = "{SettingKey} is ignored on a jobs host, which always runs jobs. Remove the setting from this host's configuration.")]
    private static partial void LogSettingIgnored(ILogger logger, string settingKey);
}
