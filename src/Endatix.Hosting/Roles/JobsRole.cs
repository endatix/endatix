using Endatix.Hosting.Builders;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Audience;
using Endatix.Modules.Jobs;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Reporting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Hosting.Roles;

/// <summary>
/// What a jobs host is made of: it runs jobs and relays pending outbox rows into them, serves only the health probes,
/// migrates only the <c>jobs</c> schema, and needs no signing key.
/// </summary>
internal static class JobsRole
{
    public const string JOBS_RUN_IN_PROCESS_KEY = $"{BackgroundJobsOptions.SectionName}:{nameof(BackgroundJobsOptions.RunInProcess)}";
    public const string RELAY_RUN_IN_PROCESS_KEY = OutboxRelayServiceCollectionExtensions.RUN_IN_PROCESS_KEY;

    private static readonly string[] _runInProcessKeys = [JOBS_RUN_IN_PROCESS_KEY, RELAY_RUN_IN_PROCESS_KEY];

    public static IReadOnlyList<string> RunInProcessKeys => _runInProcessKeys;

    /// <summary>
    /// Adds a configuration source that sets both <c>RunInProcess</c> settings to true: running jobs and relaying into
    /// them is what the host is for. Being a source of its own, it still wins after an earlier source reloads; a source
    /// added after it, or a write to the configuration after it, wins, which <see cref="RunInProcessCheck"/> refuses at
    /// startup.
    /// </summary>
    public static void RunEverythingInProcess(IConfigurationBuilder configuration) =>
        configuration.Add(new RunInProcessSource());

    /// <summary>Composes the jobs host on <paramref name="builder"/>, in the order the combined host's defaults use.</summary>
    public static void Compose(EndatixBuilder builder)
    {
        // First, so the host stops before it migrates or schedules anything.
        builder.Services.AddHostedService<RunInProcessCheck>();
        builder.Services.AddHostedService<IgnoredSettingsWarning>();

        builder.Logging.UseDefaults();
        builder.Persistence.UseJobsDefaults(builder.GetConfiguredDatabaseProvider());
        builder.Infrastructure.UseJobsDefaults();
        builder.HealthChecks.UseDefaults();
        builder.Telemetry.UseDefaults();

        // The Jobs API module is left out: it only adds endpoints. Audience and Reporting bring job handlers and
        // outbox subscribers that only a host running jobs can execute.
        builder.UseModule(JobsModule.Instance);
        builder.UseModule(AudienceModule.Instance);
        builder.UseModule(ReportingModule.Instance);
        builder.KeepSchemasOf(module => module == JobsModule.Instance);
    }

    /// <summary>
    /// The <c>RunInProcess</c> keys the operator's sources, every source but the role's, set to something other than
    /// true. Read from the configuration the host ends up with, since sources can still change after the role is composed.
    /// </summary>
    public static List<string> IgnoredKeys(IConfiguration configuration)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return [];
        }

        var operatorProviders = root.Providers.Where(provider => provider is not RunInProcessProvider).Reverse().ToList();
        return _runInProcessKeys.Where(key => SetsOtherThanTrue(ValueIn(operatorProviders, key))).ToList();
    }

    // Providers are searched last first, as the configuration root does.
    private static string? ValueIn(List<IConfigurationProvider> providers, string key) =>
        providers.Select(provider => provider.TryGet(key, out var value) ? value : null).FirstOrDefault(value => value is not null);

    private static bool SetsOtherThanTrue(string? value) =>
        value is not null && !(bool.TryParse(value, out var on) && on);

    private sealed class RunInProcessSource : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new RunInProcessProvider();
    }

    private sealed class RunInProcessProvider : ConfigurationProvider
    {
        public RunInProcessProvider()
        {
            foreach (var key in _runInProcessKeys)
            {
                Data[key] = bool.TrueString;
            }
        }
    }
}
