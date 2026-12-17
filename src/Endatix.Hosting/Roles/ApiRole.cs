using Endatix.Hosting.Builders;
using Endatix.Modules.Jobs;

namespace Endatix.Hosting.Roles;

/// <summary>
/// What an API host is made of: the combined host, except that it runs no job, relays no outbox row and leaves the
/// <c>jobs</c> schema to the jobs host. It still enqueues jobs, which a jobs host runs.
/// </summary>
internal static class ApiRole
{
    /// <summary>Composes the API host on <paramref name="builder"/>.</summary>
    public static void Compose(EndatixBuilder builder)
    {
        RunInProcessSettings.Force(builder.Configuration, builder.Services, runInProcess: false, HostRole.Api);

        builder.UseDefaults();
        builder.KeepSchemasOf(module => module != JobsModule.Instance);
    }
}
