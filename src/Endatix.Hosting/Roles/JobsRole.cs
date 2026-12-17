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
    public const string RUN_IN_PROCESS_KEY = $"{BackgroundJobsOptions.SectionName}:{nameof(BackgroundJobsOptions.RunInProcess)}";

    /// <summary>
    /// The host's configuration with <see cref="RUN_IN_PROCESS_KEY"/> set to true, as the services registered while the
    /// host is composed read it: running jobs is what the host is for.
    /// </summary>
    public static IConfiguration ConfigurationFor(IConfiguration hostConfiguration) =>
        new ConfigurationBuilder()
            .AddConfiguration(hostConfiguration)
            .AddInMemoryCollection(new Dictionary<string, string?> { [RUN_IN_PROCESS_KEY] = bool.TrueString })
            .Build();

    /// <summary>Composes the jobs host on <paramref name="builder"/>, in the order the combined host's defaults use.</summary>
    /// <param name="builder">A builder over <see cref="ConfigurationFor"/>.</param>
    /// <param name="hostConfiguration">The host's own configuration, to tell whether it sets what the role ignores.</param>
    public static void Compose(EndatixBuilder builder, IConfiguration hostConfiguration)
    {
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

        RunJobsWhateverTheSetting(builder.Services, hostConfiguration);
    }

    // The scheduler reads the bound options when it starts, from the host's configuration rather than the one the role
    // composed with.
    private static void RunJobsWhateverTheSetting(IServiceCollection services, IConfiguration hostConfiguration)
    {
        services.PostConfigure<BackgroundJobsOptions>(options => options.RunInProcess = true);
        if (RunInProcessIgnoredWarning.AppliesTo(hostConfiguration))
        {
            services.AddHostedService<RunInProcessIgnoredWarning>();
        }
    }
}
