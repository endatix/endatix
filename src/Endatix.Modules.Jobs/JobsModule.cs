using System.Reflection;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Jobs.Features;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Jobs;

/// <summary>
/// Background Jobs module — the durable job queue.
/// </summary>
/// <remarks>
/// Enabled by default. Setting <see cref="FeatureFlags.JobsModule"/> to false skips registration
/// of the queue and its database migrations.
/// <para>
/// Whether a given process <em>executes</em> jobs is a separate question, and a configuration one:
/// every host that registers the module can enqueue, while only hosts configured to run jobs drain
/// the queue. That is what allows API and worker roles to be deployed separately from the same image.
/// </para>
/// <para>
/// The job rows live in the <c>jobs</c> schema, and so do the tables of the scheduler that fires them.
/// <c>Endatix:BackgroundJobs:RunInProcess</c> decides whether this host executes jobs or only schedules
/// them.
/// </para>
/// </remarks>
public sealed class JobsModule : IEndatixModule, IHasFeatureFlag, IHasDbMigrations
{
    /// <summary>A metrics pipeline exports this module's metrics only once it subscribes to this meter.</summary>
    public const string MeterName = "Endatix.Jobs";

    /// <summary>A tracing pipeline sees job execution only once it subscribes to this activity source.</summary>
    public const string ActivitySourceName = "Endatix.Jobs";

    /// <summary>
    /// The Quartz job class every Endatix background job runs as. An operator tool that lets callers name a job
    /// class allows only this one.
    /// </summary>
    public static string JobClassName { get; } = typeof(BackgroundJobExecution).FullName!;

    public static readonly JobsModule Instance = new();

    private JobsModule() { }

    public Assembly Assembly => typeof(JobsModule).Assembly;

    public string FeatureFlag => FeatureFlags.JobsModule;

    public void ConfigureServices(EndatixModuleBuilder builder)
    {
        AddPersistence(builder);
        builder.Services.AddScoped<IBackgroundJobQueue, BackgroundJobQueue>();
        AddValidatedOptions(builder.Services);

        builder.Services.AddSingleton(JobHandlerRegistry.Build);
        builder.Services.AddJobsScheduler(builder.Configuration);
        builder.Services.AddHostedService<JobsSchedulerHostedService>();
    }

    private static void AddPersistence(EndatixModuleBuilder builder)
    {
        if (DatabaseProviderResolver.IsPostgreSql(builder.Configuration))
        {
            AddContext<JobsPostgreSqlDbContext>(builder);
        }
        else
        {
            AddContext<JobsSqlServerDbContext>(builder);
        }
    }

    // Consumers see the context only as IJobsDbContext, so nothing downstream branches on the provider.
    private static void AddContext<TContext>(EndatixModuleBuilder builder)
        where TContext : JobsDbContextBase
    {
        builder.AddDbContextWithMigrations<TContext>(JobsPersistence.ConfigureDbContextOptions);
        builder.Services.AddScoped<IJobsDbContext>(sp => sp.GetRequiredService<TContext>());
    }

    private static void AddValidatedOptions(IServiceCollection services)
    {
        services.AddOptions<BackgroundJobsOptions>()
            .BindConfiguration(BackgroundJobsOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<BackgroundJobsOptions>, BackgroundJobsOptionsValidator>());
    }
}
