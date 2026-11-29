using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class LegacyDefinitionPublication(AppDbContext db, PublicationLock formLock,
    PublicationRequests requests, PublicationStages stages, PublicationCommit commit, PublicationAvailability availability, PublicationRun run)
    : ICommandHandler<PublishLegacyDefinition, Result<FormDefinition>>
{
    public async Task<Result<FormDefinition>> Handle(PublishLegacyDefinition request, CancellationToken cancellationToken)
    {
        if (!availability.Enabled)
        {
            return Result.Unavailable("Publication is disabled on this host.");
        }
        try
        {
            return await PublishAsync(request, cancellationToken);
        }
        catch (TransactionLockTimeoutException)
        {
            return Result.Unavailable("Publication is busy. Try again.");
        }
    }

    private async Task<Result<FormDefinition>> PublishAsync(PublishLegacyDefinition request, CancellationToken ct)
    {
        await using var transaction = new LockedSection(await formLock.BeginAsync(request.FormId, ct), db);
        var frozen = await requests.SaveLegacyDraftAsync(request, ct);
        if (!frozen.IsSuccess)
        {
            return frozen.ToErrorResult<FormDefinition>();
        }
        var publication = frozen.Value;
        var check = await stages.CheckLegacyAsync(publication, ct);
        if (!check.IsSuccess)
        {
            return check.ToErrorResult<FormDefinition>();
        }
        return await CommitAsync(publication, transaction, ct);
    }

    private async Task<Result<FormDefinition>> CommitAsync(FormPublication publication,
        LockedSection transaction, CancellationToken ct)
    {
        if (!await commit.TryApplyAsync(publication, ct))
        {
            return Result.Conflict("This form changed elsewhere.");
        }
        if (publication.FailureReason == FormPublication.NUMBER_RECONCILIATION_REQUIRED)
        {
            return Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED);
        }
        if (publication.Outcome == "unchanged")
        {
            // A legacy retry of the live document must not replace newer draft work.
            return await DefinitionAsync(publication, ct);
        }
        db.Add(publication);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await run.CompleteAsync(new(publication.TenantId, publication.FormId, publication.Id), ct);
        var completed = await db.FormPublications.SingleAsync(p => p.Id == publication.Id, ct);
        return completed.Status == "completed" ? await DefinitionAsync(completed, ct)
            : Result.Error("Publication follow-up failed. Read the active definition before retrying.");
    }

    private async Task<Result<FormDefinition>> DefinitionAsync(FormPublication publication, CancellationToken ct)
    {
        var owned = await db.FormDefinitions.SingleOrDefaultAsync(d =>
            d.Id == publication.DefinitionId && d.FormId == publication.FormId && d.TenantId == publication.TenantId, ct);
        return owned is null ? Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED) : Result.Success(owned);
    }
}
