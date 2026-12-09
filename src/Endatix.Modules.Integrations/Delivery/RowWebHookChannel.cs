using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Outbox.Engine;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed class RowWebHookChannel(WebHookPlanner planner, ConvertWebHookJob converter) : IRowWebHookChannel
{
    public string PlanningJobType => WebHookPlanner.JobType;
    public Task PlanAsync(IOutboxMessage message, CancellationToken ct) => planner.Read(message).RunAsync(ct);
    public BackgroundJobRequest PlanningJob(IOutboxMessage message, JobScope scope) => BackgroundJobRequest.Create(
        new OutboxMessageJob<WebHookPlanner>(message.Id), scope,
        dedupKey: OutboxSubscriptionServiceCollectionExtensions.DedupKeyFor(message, PlanningJobType));
    public Task<JobOutcome> ConvertAsync(BackgroundJobContext job, CancellationToken ct) => converter.ExecuteAsync(job, ct);
}
