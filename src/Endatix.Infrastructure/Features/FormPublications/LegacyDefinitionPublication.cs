using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed class LegacyDefinitionPublication(AppDbContext db, PublicationLock formLock, IActorAccessor actor,
    PublicationAvailability availability, PublicationRun run)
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
        var requestedBy = actor.Current;
        var (receipt, unconfirmed) = await formLock.ExecuteAsync<LegacyPublicationWrite, Result<LegacyCommit>>(
            (db.GetTenantId(), request.FormId), (writer, token) => writer.WriteAsync(request, requestedBy, token), ct);
        if (!receipt.IsSuccess)
        {
            return receipt.ToErrorResult<FormDefinition>();
        }
        if (receipt.Value.Key is not { } key)
        {
            return Result.Success(receipt.Value.Unchanged!);
        }
        if (unconfirmed && await formLock.ObserveStatusAsync(key, ct) is null)
        {
            return Result.Unavailable("Publication could not be confirmed. Read the active definition before retrying.");
        }
        return await FinishAsync(key, ct);
    }

    private async Task<Result<FormDefinition>> FinishAsync(PublicationKey key, CancellationToken ct)
    {
        if (!await ConfirmFollowUpAsync(key, ct))
        {
            return Result.Unavailable("The definition was committed, but publication follow-up could not be confirmed. Read the active definition; do not automatically resend this request.");
        }
        var completed = await PublicationLock.Rows(db, key).AsNoTracking().SingleAsync(ct);
        return completed.Status == "completed" ? await LegacyPublicationWrite.DefinitionAsync(db, completed, ct)
            : Result.Error("Publication follow-up failed. Read the active definition before retrying.");
    }

    private async Task<bool> ConfirmFollowUpAsync(PublicationKey key, CancellationToken ct)
    {
        try
        {
            await run.CompleteAsync(key, ct);
            return true;
        }
        catch (TransactionLockTimeoutException)
        {
            return await formLock.ObserveStatusAsync(key, ct) == "completed";
        }
    }
}

internal sealed record LegacyCommit(FormDefinition? Unchanged, PublicationKey? Key);

internal sealed class LegacyPublicationWrite(AppDbContext db, PublicationRequests requests, PublicationStages stages, PublicationCommit commit)
{
    internal async Task<(Result<LegacyCommit>, bool)> WriteAsync(PublishLegacyDefinition request, Actor requestedBy, CancellationToken ct)
    {
        var frozen = await requests.SaveLegacyDraftAsync(request, requestedBy, ct);
        if (!frozen.IsSuccess)
        {
            return (frozen.ToErrorResult<LegacyCommit>(), false);
        }
        var publication = frozen.Value;
        var check = await stages.CheckLegacyAsync(publication, ct);
        if (!check.IsSuccess)
        {
            return (check.ToErrorResult<LegacyCommit>(), false);
        }
        return await SaveAsync(publication, ct);
    }

    private async Task<(Result<LegacyCommit>, bool)> SaveAsync(FormPublication publication, CancellationToken ct)
    {
        var decision = await commit.TryApplyAsync(publication, ct);
        if (decision != CommitDecision.Applied)
        {
            return (RejectedCommit(decision), false);
        }
        if (publication.Outcome == "unchanged")
        {
            // A legacy retry of the live document must not replace newer draft work.
            var unchanged = await DefinitionAsync(db, publication, ct);
            return (unchanged.IsSuccess ? Result.Success(new LegacyCommit(unchanged.Value, null)) : unchanged.ToErrorResult<LegacyCommit>(), false);
        }
        db.Add(publication);
        await db.SaveChangesAsync(ct);
        return (Result.Success(new LegacyCommit(null, new(publication.TenantId, publication.FormId, publication.Id))), true);
    }

    private static Result<LegacyCommit> RejectedCommit(CommitDecision decision) =>
        decision == CommitDecision.NumberReconciliation ? Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED)
            : Result.Conflict("This form changed elsewhere.");

    internal static async Task<Result<FormDefinition>> DefinitionAsync(AppDbContext context, FormPublication publication, CancellationToken ct)
    {
        var owned = await context.FormDefinitions.AsNoTracking().SingleOrDefaultAsync(d =>
            d.Id == publication.DefinitionId && d.FormId == publication.FormId && d.TenantId == publication.TenantId, ct);
        return owned is null ? Result.Unavailable(FormPublication.NUMBER_RECONCILIATION_REQUIRED) : Result.Success(owned);
    }
}
