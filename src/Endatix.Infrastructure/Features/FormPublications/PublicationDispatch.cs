using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data.Locking;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal interface IPublicationDispatch
{
    Task AdvanceAsync(PublicationKey key, string status, CancellationToken ct);
}

internal sealed class QueuedPublicationDispatch(IBackgroundJobQueue queue, ISender sender, PublicationRun run) : IPublicationDispatch
{
    public async Task AdvanceAsync(PublicationKey key, string status, CancellationToken ct)
    {
        var checking = status is "queued" or "checking";
        var request = checking
            ? BackgroundJobRequest.Create(new CheckPublication(key.FormId, key.Id), key.TenantId, dedupKey: $"{key.Id}:check")
            : BackgroundJobRequest.Create(new CommitPublication(key.FormId, key.Id), key.TenantId, dedupKey: $"{key.Id}:commit");
        var jobId = await queue.EnqueueAsync(request, ct);
        var state = await sender.Send(new ReadJobStatus(key.TenantId, jobId), ct);
        if (state is JobStatus.DeadLettered or JobStatus.Failed or JobStatus.Canceled or JobStatus.Completed)
        {
            // A successful job has moved beyond this stage. Reconciliation compares the
            // observed status again under lock, so it never fails a winner that advanced.
            await run.FailStageAsync(key, status, ct);
        }
    }
}

internal sealed class InlinePublicationDispatch(PublicationRun run, ILogger<InlinePublicationDispatch> logger) : IPublicationDispatch
{
    public async Task AdvanceAsync(PublicationKey key, string status, CancellationToken ct)
    {
        try
        {
            await (status is "queued" or "checking" ? run.CheckAsync(key, ct) : run.CommitAsync(key, ct));
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries is [{ Entity: FormPublication }])
        {
            // A competing runner already advanced the operation. The next tick reads its stage.
        }
        catch (TransactionLockTimeoutException)
        {
            // A delivery holding the lock may still be advancing this operation.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not run the stage of publication {PublicationId}", key.Id);
            await run.FailStageAsync(key, status, ct);
        }
    }
}
