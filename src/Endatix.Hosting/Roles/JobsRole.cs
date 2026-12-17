using Endatix.Hosting.Builders;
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
    public const string RELAY_RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";

    private static readonly string[] _runInProcessKeys = [JOBS_RUN_IN_PROCESS_KEY, RELAY_RUN_IN_PROCESS_KEY];

    /// <summary>Composes the jobs host on <paramref name="builder"/>, in the order the combined host's defaults use.</summary>
    public static void Compose(EndatixBuilder builder)
    {
        WarnAbout(RunEverythingInProcess(builder.Configuration), builder.Services);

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
    /// Sets both <c>RunInProcess</c> settings to true in the host's configuration, which every reader of them sees: running
    /// jobs and relaying into them is what the host is for. Returns the keys the host had set to something else.
    /// </summary>
    private static List<string> RunEverythingInProcess(IConfiguration configuration)
    {
        var ignored = _runInProcessKeys.Where(key => SetsOtherThanTrue(configuration, key)).ToList();
        var forced = _runInProcessKeys.ToDictionary(key => key, _ => (string?)bool.TrueString);

        // A source added last wins over every earlier one, also after a reload.
        if (configuration is IConfigurationBuilder sources)
        {
            sources.AddInMemoryCollection(forced);
            return ignored;
        }

        foreach (var (key, value) in forced)
        {
            configuration[key] = value;
        }

        return ignored;
    }

    private static bool SetsOtherThanTrue(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !(bool.TryParse(value, out var on) && on);

    private static void WarnAbout(List<string> ignoredKeys, IServiceCollection services)
    {
        if (ignoredKeys.Count == 0)
        {
            return;
        }

        services.AddSingleton(new IgnoredSettings(ignoredKeys));
        services.AddHostedService<IgnoredSettingsWarning>();
    }
}
