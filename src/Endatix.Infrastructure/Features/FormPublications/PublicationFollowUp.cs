using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class PublicationFollowUp(AppDbContext db, PublicationStages stages, IPublisher events, ILogger<PublicationFollowUp> logger)
{
    internal async Task<(bool Saved, bool Commit)> SaveAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            await StageAsync(publication, ct);
            await SaveTerminalAsync(publication, ct);
            return (true, true);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            // The execution strategy must not replay effects to retry the terminal write.
            logger.LogError(error, "Could not finalize publication {PublicationId}", publication.Id);
            return (false, false);
        }
    }

    private async Task StageAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            if (await RunAsync(publication, ct))
            {
                publication.Complete();
                return;
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogError(error, "Follow-up stage failed for publication {PublicationId}", publication.Id);
        }
        publication.Fail();
    }

    private async Task<bool> RunAsync(FormPublication publication, CancellationToken ct)
    {
        if (publication.Outcome == "published")
        {
            await events.Publish(new FormDefinitionChangedEvent(publication.FormId), ct);
        }
        var after = await stages.RunAsync(publication, PublicationPhase.AfterCommit, ct);
        return after.IsSuccess;
    }

    private async Task SaveTerminalAsync(FormPublication publication, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException conflict) when (conflict.Entries is [{ Entity: FormPublication }])
        {
            // A disabled delivery can stop the operation without waiting on a stage.
            await db.Entry(publication).ReloadAsync(ct);
            if (publication.CompletedAt is null)
            {
                throw;
            }
        }
    }
}
