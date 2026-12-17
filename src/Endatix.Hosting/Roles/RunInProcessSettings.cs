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
    public const string JOBS_KEY = $"{BackgroundJobsOptions.SectionName}:{nameof(BackgroundJobsOptions.RunInProcess)}";
    public const string RELAY_KEY = "Endatix:Outbox:RunInProcess";

    private static readonly string[] _keys = [JOBS_KEY, RELAY_KEY];

    /// <summary>
    /// Sets both settings to <paramref name="runInProcess"/> in the host's configuration, which every reader of them
    /// sees, and warns at startup once for each setting the host had set to something else.
    /// </summary>
    public static void Force(IConfiguration configuration, IServiceCollection services, bool runInProcess, HostRole role)
    {
        var ignored = _keys.Where(key => SetsOtherThan(configuration, key, runInProcess)).ToList();
        Set(configuration, runInProcess);
        if (ignored.Count == 0)
        {
            return;
        }

        services.AddSingleton(new IgnoredSettings(ignored, role));
        services.AddHostedService<IgnoredSettingsWarning>();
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
