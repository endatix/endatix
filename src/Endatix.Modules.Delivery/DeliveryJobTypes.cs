using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Delivery;

/// <summary>Assigns a stable, independently configurable Jobs type to a delivery channel.</summary>
[Experimental("ENDATIX0014")]
public static class DeliveryJobRegistration
{
    /// <summary>Keep the mapping for the lifetime of the target kind, including while old jobs drain.</summary>
    public static IServiceCollection AddDeliveryJobType(this IServiceCollection services, string targetKind, string jobType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobType);
        services.AddSingleton(new ChannelJobType(targetKind, jobType));
        services.AddBackgroundJobHandler(jobType, sp => new ChannelJob(jobType, sp.GetRequiredService<DeliveryJobHandler>()));
        services.AddScoped<IJobDeadLetterHandler>(sp => new ChannelDeadLetter(jobType, sp.GetRequiredService<DeliveryExhaustion>()));
        return services;
    }
}

internal sealed record ChannelJobType(string TargetKind, string JobType);

internal sealed class DeliveryJobTypes(IEnumerable<ChannelJobType> registrations)
{
    private readonly Dictionary<string, string> _types = registrations.ToDictionary(r => r.TargetKind, r => r.JobType, StringComparer.Ordinal);
    internal string For(string targetKind) => _types.GetValueOrDefault(targetKind, RunPayload.JobType);
}

internal sealed class ChannelJob(string jobType, DeliveryJobHandler handler) : IBackgroundJobHandler
{
    public string JobType => jobType;
    public Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, CancellationToken cancellationToken) =>
        handler.ExecuteAsync(job, cancellationToken);
}

internal sealed class ChannelDeadLetter(string jobType, DeliveryExhaustion exhaustion) : IJobDeadLetterHandler
{
    public string JobType => jobType;
    public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken) =>
        job.JobType == JobType ? exhaustion.OnDeadLetteredAsync(job, cancellationToken) : Task.CompletedTask;
}
