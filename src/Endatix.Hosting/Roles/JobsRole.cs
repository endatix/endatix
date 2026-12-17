using Endatix.Hosting.Builders;
using Endatix.Modules.Audience;
using Endatix.Modules.Jobs;
using Endatix.Modules.Reporting;

namespace Endatix.Hosting.Roles;

/// <summary>
/// What a jobs host is made of: it runs jobs and relays pending outbox rows into them, serves only the health probes,
/// migrates only the <c>jobs</c> schema, and needs no signing key.
/// </summary>
internal static class JobsRole
{
    /// <summary>Composes the jobs host on <paramref name="builder"/>, in the order the combined host's defaults use.</summary>
    public static void Compose(EndatixBuilder builder)
    {
        RunInProcessSettings.Force(builder.Configuration, builder.Services, runInProcess: true, HostRole.Jobs);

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
}
