using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.Infrastructure.Features.BackgroundJobs;

/// <summary>
/// Registers background job handlers so that running a job builds only the handler of its job type.
/// </summary>
/// <remarks>
/// Each handler is registered twice: keyed by its job type, which is what a job run resolves, and as a plain
/// <see cref="IBackgroundJobHandler"/>, which the host reads once at startup to learn and validate the job types
/// it can run. A handler registered only as a plain <see cref="IBackgroundJobHandler"/> still runs, but every run
/// of its job type then builds every registered handler to find it.
/// </remarks>
public static class BackgroundJobHandlerServiceCollectionExtensions
{
    /// <summary>Registers <typeparamref name="THandler"/>, keyed by the job type of <typeparamref name="TPayload"/>.</summary>
    public static IServiceCollection AddBackgroundJobHandler<THandler, TPayload>(this IServiceCollection services)
        where THandler : BackgroundJobHandler<TPayload>
        where TPayload : IBackgroundJobPayload
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddKeyedScoped<IBackgroundJobHandler, THandler>(TPayload.JobType);
        services.AddScoped<IBackgroundJobHandler, THandler>();
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="THandler"/>, keyed by the job type of <typeparamref name="TPayload"/>, with the
    /// settings that job type runs with where the host configures none of its own.
    /// </summary>
    public static IServiceCollection AddBackgroundJobHandler<THandler, TPayload>(
        this IServiceCollection services,
        BackgroundJobTypeDefaults defaults)
        where THandler : BackgroundJobHandler<TPayload>
        where TPayload : IBackgroundJobPayload
    {
        ArgumentNullException.ThrowIfNull(defaults);

        return services
            .AddBackgroundJobHandler<THandler, TPayload>()
            .AddBackgroundJobTypeDefaults(TPayload.JobType, defaults);
    }

    /// <summary>
    /// Registers a handler built by <paramref name="factory"/>, keyed by <paramref name="jobType"/>, for a handler
    /// that implements <see cref="IBackgroundJobHandler"/> directly. The host refuses to start when the handler
    /// declares a job type other than <paramref name="jobType"/>.
    /// </summary>
    public static IServiceCollection AddBackgroundJobHandler(
        this IServiceCollection services,
        string jobType,
        Func<IServiceProvider, IBackgroundJobHandler> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(factory);

        services.AddKeyedScoped(jobType, (provider, _) => factory(provider));
        services.AddScoped(factory);
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="THandler"/> to be called when a job of the job type of <typeparamref name="TPayload"/>
    /// is dead-lettered, keyed by that job type, so a dead-letter builds only its own type's handlers. A job type may
    /// have more than one; each is built in a scope of its own when it is called, so one that cannot be built, or that
    /// leaves its scope's services in a bad state, does not keep the others from running.
    /// </summary>
    public static IServiceCollection AddJobDeadLetterHandler<THandler, TPayload>(this IServiceCollection services)
        where THandler : class, IJobDeadLetterHandler
        where TPayload : IBackgroundJobPayload
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<THandler>();
        Func<IServiceProvider, IJobDeadLetterHandler> build = provider => provider.GetRequiredService<THandler>();
        services.AddKeyedSingleton(TPayload.JobType, build);
        return services;
    }

    /// <summary>
    /// Declares the settings <paramref name="jobType"/> runs with where the host configures none of its own, for a
    /// handler registered by a factory.
    /// </summary>
    public static IServiceCollection AddBackgroundJobTypeDefaults(
        this IServiceCollection services,
        string jobType,
        BackgroundJobTypeDefaults defaults)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        ArgumentNullException.ThrowIfNull(defaults);

        services.AddSingleton(defaults with { JobType = jobType });
        return services;
    }
}
