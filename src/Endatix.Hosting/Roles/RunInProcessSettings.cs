using Endatix.Hosting.Builders;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Hosting.Roles;

/// <summary>
/// The two settings that say whether a host runs jobs and relays the outbox into them. A role host decides both by what
/// it is for, whatever its configuration says.
/// </summary>
internal static class RunInProcessSettings
{
    private const string JOBS_KEY = $"{BackgroundJobsOptions.SectionName}:{nameof(BackgroundJobsOptions.RunInProcess)}";
    private const string RELAY_KEY = "Endatix:Outbox:RunInProcess";

    private static readonly string[] _keys = [JOBS_KEY, RELAY_KEY];

    /// <summary>
    /// Sets both settings in the host's configuration, which every reader of them sees, to true on a jobs host and to
    /// false on an API host, and warns at startup once for each setting the host had set to something else.
    /// </summary>
    public static void Force(EndatixBuilder builder, HostRole role)
    {
        var runInProcess = role switch
        {
            HostRole.Jobs => true,
            HostRole.Api => false,
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown host role."),
        };
        var ignored = _keys.Where(key => SetsOtherThan(builder.Configuration, key, runInProcess)).ToList();
        Set(builder.Configuration, runInProcess);
        if (ignored.Count == 0)
        {
            return;
        }

        builder.Services.AddSingleton(new IgnoredSettings(ignored, role));
        builder.Services.AddHostedService<IgnoredSettingsWarning>();
    }

    private static void Set(IConfiguration configuration, bool runInProcess)
    {
        var forced = _keys.ToDictionary(key => key, _ => (string?)runInProcess.ToString());

        // A source added last wins over every earlier one, also after a reload.
        if (configuration is IConfigurationBuilder sources)
        {
            sources.AddInMemoryCollection(forced);
            return;
        }

        foreach (var (key, value) in forced)
        {
            configuration[key] = value;
        }
    }

    private static bool SetsOtherThan(IConfiguration configuration, string key, bool runInProcess) =>
        configuration[key] is { } value && !(bool.TryParse(value, out var on) && on == runInProcess);
}
