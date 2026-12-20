using Endatix.Hosting.Builders;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Roles;

/// <summary>
/// The two settings that say whether a host runs jobs and relays the outbox into them. A role host decides both by what
/// it is for, whatever its configuration says: true on a jobs host, false on an API host.
/// </summary>
internal static class RunInProcessSettings
{
    private const string JOBS_KEY = $"{BackgroundJobsOptions.SectionName}:{nameof(BackgroundJobsOptions.RunInProcess)}";

    private static readonly string[] _keys = [JOBS_KEY, OutboxRelayServiceCollectionExtensions.RUN_IN_PROCESS_KEY];

    public static IReadOnlyList<string> Keys => _keys;

    /// <summary>
    /// Adds a configuration source that sets both settings to the role's value. Being a source of its own, it still
    /// wins after an earlier source reloads; a source added after it, or a write to the configuration after it, wins,
    /// which <see cref="RunInProcessCheck"/> refuses at startup.
    /// </summary>
    public static void Force(IConfigurationBuilder configuration, HostRole role) =>
        configuration.Add(new ForcedSource(ValueOf(role)));

    /// <summary>
    /// Registers, first, the startup check that the role's value is still in effect, then the warning about each
    /// setting the operator's sources set to something else.
    /// </summary>
    public static void Guard(EndatixBuilder builder, HostRole role)
    {
        // First, so the host stops before it migrates or schedules anything.
        builder.Services.AddHostedService(provider =>
            new RunInProcessCheck(provider.GetRequiredService<IConfiguration>(), role));
        builder.Services.AddHostedService(provider => new IgnoredSettingsWarning(
            provider.GetRequiredService<IConfiguration>(),
            role,
            provider.GetRequiredService<ILogger<IgnoredSettingsWarning>>()));
    }

    public static bool ValueOf(HostRole role) => role switch
    {
        HostRole.Jobs => true,
        HostRole.Api => false,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown host role."),
    };

    public static string EntryPointOf(HostRole role) => role switch
    {
        HostRole.Jobs => "ConfigureEndatixJobs()",
        HostRole.Api => "ConfigureEndatixApi()",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown host role."),
    };

    public static string PurposeOf(HostRole role) => role switch
    {
        HostRole.Jobs => "A jobs host always runs jobs and relays the outbox",
        HostRole.Api => "An API host never runs jobs or relays the outbox",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown host role."),
    };

    /// <summary>
    /// The keys the operator's sources, every source but the role's, set to something other than the role's value.
    /// Read from the configuration the host ends up with, since sources can still change after the role is composed.
    /// </summary>
    public static List<string> IgnoredKeys(IConfiguration configuration, HostRole role)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return [];
        }

        var runInProcess = ValueOf(role);
        var operatorProviders = root.Providers.Where(provider => provider is not ForcedProvider).Reverse().ToList();
        return _keys.Where(key => SetsOtherThan(ValueIn(operatorProviders, key), runInProcess)).ToList();
    }

    // Providers are searched last first, as the configuration root does.
    private static string? ValueIn(List<IConfigurationProvider> providers, string key) =>
        providers.Select(provider => provider.TryGet(key, out var value) ? value : null).FirstOrDefault(value => value is not null);

    private static bool SetsOtherThan(string? value, bool runInProcess) =>
        value is not null && !(bool.TryParse(value, out var on) && on == runInProcess);

    private sealed class ForcedSource(bool runInProcess) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new ForcedProvider(runInProcess);
    }

    private sealed class ForcedProvider : ConfigurationProvider
    {
        public ForcedProvider(bool runInProcess)
        {
            foreach (var key in _keys)
            {
                Data[key] = runInProcess.ToString();
            }
        }
    }
}
