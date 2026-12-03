using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Features.BackgroundJobs;

/// <summary>
/// Registers work that runs as a background job where the host has a job queue, and inline in the request where it
/// has none, so callers never branch on which.
/// </summary>
[Experimental("ENDATIX0007")]
public static class QueuedOrInlineServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TService"/> per scope: <paramref name="queued"/> over the host's
    /// <see cref="IBackgroundJobQueue"/> when the Jobs module registered one, else <paramref name="inline"/>.
    /// </summary>
    public static IServiceCollection AddQueuedOrInline<TService>(
        this IServiceCollection services,
        Func<IServiceProvider, IBackgroundJobQueue, TService> queued,
        Func<IServiceProvider, TService> inline)
        where TService : class =>
        services.AddScoped(provider =>
            provider.GetService<IBackgroundJobQueue>() is { } queue
                ? queued(provider, queue)
                : inline(provider));
}
